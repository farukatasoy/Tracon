using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Playwright;
using Tracon.Testing;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The file memory panel of an agent: the files the agent wrote in a real run, and the erasure behind its
/// confirmation.
/// </summary>
/// <remarks>
/// The files are written by the agent itself through its file memory tool, so the screen, the endpoints and the
/// directory the compiler writes to are proven together.
/// </remarks>
public sealed class AgentFileMemoryPanelTests(BrowserFixture browsers)
{
    private const string Agent = "noter";
    private const string Provider = "memory";

    [Fact]
    public async Task The_panel_lists_what_the_agent_wrote_and_erases_it_after_the_confirmation()
    {
        using var model = new FakeModelProvider(Provider)
            .CallsTool("file_memory_write", new { fileName = "colour.md", content = "the favourite colour is teal" })
            .RespondsWith("Saved.");
        await using var host = await UiHost.StartAsync(configureTracon: builder => builder
            .AddModelProvider(model)
            .AddAgent(new AgentDefinition
            {
                Name = Agent,
                Instructions = "Keep notes.",
                Model = new ModelBinding { Provider = Provider, Model = "memory-1" },
                Memory = new MemorySettings { EnableFileMemory = true },
                Origin = AgentDefinitionOrigin.Code,
            }));
        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };

        using (var run = await api.PostAsJsonAsync($"api/agents/{Agent}/run", new { message = "remember my colour", sessionId = "s1" }))
        {
            run.EnsureSuccessStatusCode();
            await run.Content.ReadAsStringAsync();
        }

        await using var session = await Session.OpenAsync(browsers, host, locale: "en-US");
        await session.Page.GotoAsync($"{host.UiAddress}/agents/{Agent}");

        var files = session.Page.GetByTestId("file-memory-file");
        await Expect(files).ToHaveCountAsync(2);
        await Expect(session.Page.GetByRole(AriaRole.Cell, new() { Name = "colour.md", Exact = true })).ToBeVisibleAsync();
        await Expect(session.Page.GetByRole(AriaRole.Cell, new() { Name = "memories.md", Exact = true })).ToBeVisibleAsync();

        await session.Page.GetByTestId("file-memory-erase").ClickAsync();
        var dialog = session.Page.GetByTestId("confirm-erase-file-memory");
        await Expect(dialog).ToContainTextAsync("2 file(s)");

        // Cancel changes nothing.
        await session.Page.GetByTestId("confirm-cancel").ClickAsync();
        await Expect(dialog).ToBeHiddenAsync();
        (await CountAsync(api)).ShouldBe(2);

        await session.Page.GetByTestId("file-memory-erase").ClickAsync();
        await session.Page.GetByTestId("confirm-accept").ClickAsync();

        await Expect(files).ToHaveCountAsync(0);
        await Expect(session.Page.GetByText("No file memory", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(session.Page.GetByTestId("file-memory-erase")).ToHaveCountAsync(0);
        (await CountAsync(api)).ShouldBe(0);

        var audit = await api.GetFromJsonAsync<JsonElement>("api/audit?action=agent.file-memory.erased");
        audit.EnumerateArray().ShouldHaveSingleItem().GetProperty("entity").GetString().ShouldBe("agent:" + Agent);
    }

    private static async Task<int> CountAsync(HttpClient api)
        => (await api.GetFromJsonAsync<JsonElement>($"api/agents/{Agent}/file-memory")).GetProperty("totalFiles").GetInt32();
}
