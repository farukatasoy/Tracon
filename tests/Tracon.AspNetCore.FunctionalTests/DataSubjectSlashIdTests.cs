using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// A data subject id is one path segment the client percent-encodes: the resolver, the audit entry and the export act on
/// the id the caller meant, also when it holds '/'.
/// </summary>
/// <remarks>Kestrel, not the test server: the server reads the id from the request target, which the test server does not give.</remarks>
public sealed class DataSubjectSlashIdTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("team/42", "team%2F42")]
    // A literal '%2F' is sent as '%252F' and stays literal.
    [InlineData("a%2Fb", "a%252Fb")]
    public async Task The_preview_the_export_and_the_erasure_act_on_the_id_the_caller_encoded(string subjectId, string encoded)
    {
        var resolver = new RecordingResolver();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(static options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IDataSubjectResolver>(resolver);
        using var database = new TempSqliteDatabase("data-subject-slash");
        builder.Services.AddTracon().UseSqlite(database.ConnectionString);
        await using var app = builder.Build();
        app.MapTracon("/tracon");
        await app.StartAsync(Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        await ShouldSucceedAsync(await client.DeleteAsync(Route(encoded), Token));
        await ShouldSucceedAsync(await client.GetAsync(Route(encoded + "/export"), Token));
        await ShouldSucceedAsync(await client.DeleteAsync(Route(encoded + "?dryRun=false"), Token));

        resolver.Seen.ShouldBe([subjectId, subjectId, subjectId]);

        var audit = await client.GetStringAsync(new Uri("/tracon/api/audit?action=data_subject.erase", UriKind.Relative), Token);
        using var entries = JsonDocument.Parse(audit);
        var entry = entries.RootElement.EnumerateArray().ShouldHaveSingleItem();
        entry.GetProperty("entity").GetString().ShouldBe($"data-subject:{subjectId}");

        using var erased = JsonDocument.Parse(entry.GetProperty("after").GetString()!);
        erased.RootElement.GetProperty("subjectId").GetString().ShouldBe(subjectId);
    }

    private static Uri Route(string subject) => new($"/tracon/api/data-subjects/{subject}", UriKind.Relative);

    private static async Task ShouldSucceedAsync(HttpResponseMessage response)
    {
        using (response)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Token));
        }
    }

    private sealed class RecordingResolver : IDataSubjectResolver
    {
        public List<string> Seen { get; } = [];

        public ValueTask<DataSubjectScope> ResolveAsync(string subjectId, string tenantId, CancellationToken cancellationToken = default)
        {
            Seen.Add(subjectId);

            return new(new DataSubjectScope { SessionIds = [], RunIds = [], ConversationIds = [] });
        }
    }
}
