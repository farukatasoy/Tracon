using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The privacy screen: preview a data subject's erasure, erase it, and find the erasure in the audit trail.
/// </summary>
/// <remarks>
/// The host stores in SQLite because erasure reaches SQL storage only. The resolver maps one subject to the session the
/// test creates through the API, so the rows the screen counts are real ones.
/// </remarks>
public sealed class PrivacyTests(BrowserFixture browsers)
{
    private const string Subject = "user-42";

    private const string SessionId = "privacy-e2e-session";

    [Fact]
    public async Task An_administrator_exports_previews_erases_and_finds_the_erasure_in_the_audit_trail()
    {
        using var database = new TempSqliteDatabase("privacy-e2e");
        await using var host = await UiHost.StartAsync(
            configureServices: static services => services.AddSingleton<IDataSubjectResolver>(new OneSessionResolver()),
            configureTracon: tracon => tracon.UseSqlite(database.ConnectionString));
        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };
        await RunInSessionAsync(api);

        await using var session = await Session.OpenAsync(browsers, host);
        var page = session.Page;

        await page.GotoAsync($"{host.UiAddress}/privacy");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Privacy", Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByTestId("privacy-delete")).ToBeDisabledAsync();

        await page.GetByTestId("privacy-subject").FillAsync(Subject);

        var download = await page.RunAndWaitForDownloadAsync(() => page.GetByTestId("privacy-export").ClickAsync());
        download.SuggestedFilename.ShouldBe($"data-subject-export-{Subject}.json");

        await using (var stream = await download.CreateReadStreamAsync())
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            (await reader.ReadToEndAsync()).ShouldContain(SessionId);
        }

        await Expect(page.GetByTestId("privacy-export-result")).ToContainTextAsync("could not be read: 0.");

        await page.GetByTestId("privacy-preview").ClickAsync();
        var preview = page.GetByTestId("privacy-preview-result");
        await Expect(preview.GetByRole(AriaRole.Row, new() { Name = "sessions 1", Exact = true })).ToBeVisibleAsync();
        await Expect(preview.GetByRole(AriaRole.Row, new() { Name = "runs 1", Exact = true })).ToBeVisibleAsync();

        await page.GetByTestId("privacy-delete").ClickAsync();
        await page.GetByTestId("privacy-confirm-id").FillAsync(Subject);

        var erased = await page.RunAndWaitForResponseAsync(
            () => page.GetByTestId("confirm-accept").ClickAsync(),
            response => string.Equals(response.Request.Method, "DELETE", StringComparison.Ordinal) && response.Url.Contains("dryRun=false", StringComparison.Ordinal));
        erased.Status.ShouldBe(200);
        var answer = (await erased.JsonAsync())!.Value.GetProperty("rowsByTarget");

        var result = page.GetByTestId("privacy-result");
        await Expect(result).ToBeVisibleAsync();

        foreach (var target in answer.EnumerateObject())
        {
            await Expect(result.GetByRole(AriaRole.Row, new() { Name = $"{target.Name} {target.Value.GetInt32()}", Exact = true }))
                .ToBeVisibleAsync();
        }

        answer.GetProperty("sessions").GetInt32().ShouldBe(1);
        await Expect(page.GetByTestId("privacy-delete")).ToBeDisabledAsync();

        using (var gone = await api.GetAsync(new Uri($"api/sessions/{SessionId}", UriKind.Relative)))
        {
            gone.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        var audit = await api.GetFromJsonAsync<JsonElement>("api/audit?action=data_subject.erase");
        var entry = audit.EnumerateArray().ShouldHaveSingleItem();
        entry.GetProperty("entity").GetString().ShouldBe($"data-subject:{Subject}");

        await page.GotoAsync($"{host.UiAddress}/audit");
        await Expect(page.GetByText("data_subject.erase").First).ToBeVisibleAsync();
        await Expect(page.GetByText($"data-subject:{Subject}").First).ToBeVisibleAsync();
    }

    private static async Task RunInSessionAsync(HttpClient api)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/agents/support/run")
        {
            Content = JsonContent.Create(new { message = "Where is ORD-7?", sessionId = SessionId }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        using var response = await api.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private sealed class OneSessionResolver : IDataSubjectResolver
    {
        public ValueTask<DataSubjectScope> ResolveAsync(
            string subjectId,
            string tenantId,
            CancellationToken cancellationToken = default)
            => new(new DataSubjectScope
            {
                SessionIds = string.Equals(subjectId, Subject, StringComparison.Ordinal) ? [SessionId] : [],
                RunIds = [],
                ConversationIds = [],
            });
    }
}
