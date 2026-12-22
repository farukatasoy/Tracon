using System.Globalization;
using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Tests.Common;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Each of the four ways an attachment is deleted (the HTTP API, a session delete, retention, a data subject erasure) ends
/// with the provider's copy deleted and its row removed.
/// </summary>
/// <remarks>
/// Retention and erasure delete the attachment rows in SQL, past <see cref="IAttachmentStore"/>: only the collector, which
/// reads the map against the attachments that exist, reaches the copy from every path.
/// </remarks>
public sealed class ProviderFileDeletionTests
{
    [Fact]
    public async Task The_attachment_delete_endpoint_deletes_the_copy()
    {
        using var database = new TempSqliteDatabase("provider-file-http");
        using var provider = Files();
        await using var host = await StartAsync(provider, database);
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());
        await ProviderFileHost.RunAsync(host, "go", "http-1", attachment);

        using var response = await host.Client.DeleteAsync(
            new Uri($"/tracon/api/attachments/{attachment}", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldDeleteAsync(provider, database);
    }

    [Fact]
    public async Task A_session_delete_deletes_the_copy()
    {
        using var database = new TempSqliteDatabase("provider-file-session");
        using var provider = Files();
        await using var host = await StartAsync(provider, database);
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png(), sessionId: "gone-1");
        await ProviderFileHost.RunAsync(host, "go", "gone-1", attachment);

        using var response = await host.Client.DeleteAsync(
            new Uri("/tracon/api/sessions/gone-1", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeTrue(response.StatusCode.ToString());
        await ShouldDeleteAsync(provider, database);
    }

    [Fact]
    public async Task Retention_deletes_the_copy_at_the_collectors_next_pass()
    {
        using var database = new TempSqliteDatabase("provider-file-retention");
        using var provider = Files();
        await using var host = await StartAsync(provider, database);
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png());
        await ProviderFileHost.RunAsync(host, "go", "retention-1", attachment);

        var deleted = await host.Services.GetRequiredService<IRetentionStore>().DeleteBatchAsync(
            RetentionTargets.Attachments,
            "default",
            DateTimeOffset.UtcNow.AddDays(1),
            batchSize: 100,
            TestContext.Current.CancellationToken);
        deleted.ShouldBe(1);
        provider.Deletes.ShouldBeEmpty();

        await host.Services.GetRequiredService<ProviderFileReaper>().TickAsync(TestContext.Current.CancellationToken);

        await ShouldDeleteAsync(provider, database);
    }

    [Fact]
    public async Task A_data_subject_erasure_deletes_the_copy()
    {
        using var database = new TempSqliteDatabase("provider-file-erasure");
        using var provider = Files();
        await using var host = await StartAsync(
            provider,
            database,
            static services => services.AddSingleton<IDataSubjectResolver>(new SubjectSessionResolver()));
        var attachment = await ProviderFileHost.UploadAsync(host, ProviderFileHost.Png(), sessionId: "subject-session");
        await ProviderFileHost.RunAsync(host, "go", "subject-session", attachment);

        using var response = await host.Client.DeleteAsync(
            new Uri("/tracon/api/data-subjects/subject-1?dryRun=false", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(
            HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        await ShouldDeleteAsync(provider, database);
    }

    private static FileKeepingModelProvider Files()
    {
        var provider = new FileKeepingModelProvider();
        provider.Script.EchoesUserMessage();
        return provider;
    }

    private static Task<TraconTestHost> StartAsync(
        FileKeepingModelProvider provider,
        TempSqliteDatabase database,
        Action<IServiceCollection>? configureServices = null)
        => ProviderFileHost.StartAsync(
            provider,
            configureTracon: builder => builder.UseSqlite(options => options.ConnectionString = database.ConnectionString),
            configureServices: configureServices);

    private static async Task ShouldDeleteAsync(FileKeepingModelProvider provider, TempSqliteDatabase database)
    {
        var copy = provider.Uploads.ShouldHaveSingleItem().FileId;

        await WaitUntil.TrueAsync(
            async () => await RowCountAsync(database) == 0,
            "the provider file row was removed",
            cancellationToken: TestContext.Current.CancellationToken);

        provider.Deletes.ShouldHaveSingleItem().ShouldBe((copy, FileKeepingModelProvider.SetupKey));
    }

    private static async Task<long> RowCountAsync(TempSqliteDatabase database)
    {
        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM tracon_provider_files";

        return Convert.ToInt64(
            await command.ExecuteScalarAsync(TestContext.Current.CancellationToken),
            CultureInfo.InvariantCulture);
    }

    private sealed class SubjectSessionResolver : IDataSubjectResolver
    {
        public ValueTask<DataSubjectScope> ResolveAsync(
            string subjectId,
            string tenantId,
            CancellationToken cancellationToken = default)
            => new(new DataSubjectScope { SessionIds = ["subject-session"], RunIds = [], ConversationIds = [] });
    }
}
