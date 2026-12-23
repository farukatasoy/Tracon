using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The Attachments tab of a session against the real endpoints: its own files, their download and their delete.
/// </summary>
/// <remarks>
/// The host requires a bearer token, so a download through a plain link would be refused: the console has to fetch the
/// bytes itself.
/// </remarks>
public sealed class SessionAttachmentsTabTests(BrowserFixture browsers)
{
    private const string Token = "e2e-attachment-token";

    private const string Notes = "the notes of this session\n";

    private const string SessionId = "attachments-session";

    [Fact]
    public async Task The_tab_lists_only_this_sessions_files_and_downloads_and_deletes_them()
    {
        await using var host = await UiHost.StartAsync(authToken: Token);
        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);

        await CreateSessionAsync(api);
        var own = await UploadAsync(api, SessionId, "notes.txt", Notes);
        await UploadAsync(api, "another-session", "elsewhere.txt", "not of this session");

        await using var session = await Session.OpenAsync(browsers, host);
        await session.Page.GotoAsync(host.UiAddress);
        await session.Page.GetByLabel("Token").First.FillAsync(Token);
        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Continue", Exact = true }).ClickAsync();
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard" }).First).ToBeVisibleAsync();

        await session.Page.GotoAsync($"{host.UiAddress}/sessions/{SessionId}");
        await session.Page.GetByRole(AriaRole.Tab, new() { Name = "Attachments", Exact = true }).ClickAsync();

        var files = session.Page.GetByRole(AriaRole.Group, new() { Name = "Attachments", Exact = true });
        await Expect(files.GetByRole(AriaRole.Cell, new() { Name = "notes.txt", Exact = true })).ToBeVisibleAsync();
        await Expect(session.Page.GetByText("elsewhere.txt", new() { Exact = true })).ToHaveCountAsync(0);

        var download = await session.Page.RunAndWaitForDownloadAsync(
            () => files.GetByRole(AriaRole.Button, new() { Name = "Download notes.txt", Exact = true }).ClickAsync());

        download.SuggestedFilename.ShouldBe("notes.txt");

        await using (var stream = await download.CreateReadStreamAsync())
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            (await reader.ReadToEndAsync()).ShouldBe(Notes);
        }

        await files.GetByRole(AriaRole.Button, new() { Name = "Delete notes.txt", Exact = true }).ClickAsync();
        await session.Page.GetByTestId("confirm-accept").ClickAsync();

        await Expect(session.Page.GetByText("This session has no attachments", new() { Exact = true })).ToBeVisibleAsync();
        using var gone = await api.GetAsync($"api/attachments/{own}");
        gone.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// A file attached before the first message of a chat belongs to the session that message opens: the composer
    /// reserves the conversation before it uploads.
    /// </summary>
    [Fact]
    public async Task A_file_attached_in_a_new_chat_is_listed_on_the_session_its_first_message_opens()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);
        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");

        await SendAsync(session.Page, "first chat");
        await session.Page.GetByRole(AriaRole.Button, new() { Name = "New chat", Exact = true }).ClickAsync();
        await session.Page.GetByTestId("attachment-input").SetInputFilesAsync(
            new FilePayload { Name = "notes.txt", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(Notes) });
        await Expect(session.Page.GetByTestId("attachment-chip")).ToContainTextAsync("notes.txt");
        await SendAsync(session.Page, "read the notes");

        await session.Page.Locator("main a[href*='/sessions/']").First.ClickAsync();
        await session.Page.GetByRole(AriaRole.Tab, new() { Name = "Attachments", Exact = true }).ClickAsync();

        var files = session.Page.GetByRole(AriaRole.Group, new() { Name = "Attachments", Exact = true });
        await Expect(files.GetByRole(AriaRole.Cell, new() { Name = "notes.txt", Exact = true })).ToBeVisibleAsync();
    }

    private static async Task SendAsync(IPage page, string message)
    {
        await page.GetByTestId("playground-input").FillAsync(message);
        await page.GetByTestId("playground-send").ClickAsync();
        await Expect(page.GetByText("Echo:").First).ToBeVisibleAsync();
    }

    /// <summary>Runs the support agent once over HTTP, so the session exists.</summary>
    private static async Task CreateSessionAsync(HttpClient api)
    {
        using var run = await api.PostAsJsonAsync("api/agents/support/run", new { message = "hello", sessionId = SessionId });
        run.EnsureSuccessStatusCode();

        // The stream is read to its end above; the session row is written with the run.
        await WaitUntil.TrueAsync(
            async () =>
            {
                using var session = await api.GetAsync($"api/sessions/{SessionId}");
                return session.IsSuccessStatusCode;
            },
            "the run to write its session");
    }

    private static async Task<string> UploadAsync(HttpClient api, string sessionId, string fileName, string text)
    {
        using var content = new MultipartFormDataContent();
        using var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        content.Add(file, "file", fileName);
        using var response = await api.PostAsync($"api/attachments?sessionId={sessionId}", content);
        response.EnsureSuccessStatusCode();
        var descriptor = await response.Content.ReadFromJsonAsync<JsonElement>();

        return descriptor.GetProperty("id").GetString()!;
    }
}
