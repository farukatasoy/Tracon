using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Tracon.Tests.Shared;
using Tracon.Ui.E2ETests.Infrastructure;
using static Microsoft.Playwright.Assertions;
using static Tracon.Ui.E2ETests.Infrastructure.UiTestHelpers;

namespace Tracon.Ui.E2ETests.Ui;

/// <summary>
/// The playground: streaming, attachments, parameters, speech and voice.
/// </summary>
public sealed class PlaygroundTests(BrowserFixture browsers)
{
    [Fact]
    public async Task Playground_response_can_be_spoken_and_audio_element_plays()
    {
        // 🚨 Token is ON. This is the whole point of this test: if
        // `<audio src="api/attachments/{id}">` were written, the browser
        // would NOT attach the bearer header to the resource load and the
        // request would get a 401. The UI must fetch the bytes and wrap them
        // in an object URL.
        const string token = "e2e-audio-token";

        await using var host = await UiHost.StartAsync(authToken: token);
        await using var session = await Session.OpenAsync(browsers, host);

        // The token is entered on the shell screen; after that it is a normal session.
        await session.Page.GotoAsync(host.UiAddress);
        await session.Page.GetByLabel("Token").FillAsync(token);
        await session.Page.GetByRole(AriaRole.Button, new() { Name = "Continue" }).ClickAsync();

        // Wait for the signed-in screen before the page is loaded again: the sign-in is complete only when the dashboard
        // shows. (The 30-second failures on windows-latest were not a load racing the sign-in: the answer to the console's
        // anonymous first request arrived after the token was typed and cleared it. The console ignores that answer now;
        // ShellTests covers it.)
        await Expect(session.Page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard" }).First).ToBeVisibleAsync();

        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");

        // BUG-S4-011: the `media-src` directive did not exist at all,
        // `<audio src="blob:...">` was silently rejected (`audio.error.code=4`).
        // The presence of the `src` attribute does NOT catch this; listen for
        // the CSP violation event to prove the browser actually allowed the
        // resource to open.
        await session.Page.EvaluateAsync(
            """
            () => {
                window.__cspViolations = [];
                document.addEventListener('securitypolicyviolation', (event) => {
                    window.__cspViolations.push(event.violatedDirective);
                });
            }
            """);

        await session.Page.GetByTestId("playground-input").FillAsync("hello");
        await session.Page.GetByTestId("playground-send").ClickAsync();

        var speak = session.Page.GetByTestId("playground-speak").First;
        await Expect(speak).ToBeVisibleAsync();
        await speak.ClickAsync();

        var audio = session.Page.GetByTestId("playground-audio").First;
        await Expect(audio).ToBeVisibleAsync();

        // The source is an object URL; it must NOT be the endpoint address.
        var source = await audio.GetAttributeAsync("src");
        source.ShouldNotBeNull();
        source.StartsWith("blob:", StringComparison.Ordinal).ShouldBeTrue(source);

        var hadCspViolation = await session.Page.EvaluateAsync<bool>(
            """
            () => new Promise((resolve) => {
                if (window.__cspViolations.length > 0) { resolve(true); return; }
                setTimeout(() => resolve(window.__cspViolations.length > 0), 500);
            })
            """);
        hadCspViolation.ShouldBeFalse();
    }

    [Fact]
    public async Task Playground_asks_for_the_fields_an_mcp_server_requests_and_sends_the_answer()
    {
        // An MCP server asks the user for input in the middle of a tool call. The form is made
        // from the schema the server sent, says where the answer goes, and its answer is the next turn.
        await using var server = await ElicitingMcpServer.StartAsync();
        await using var host = await UiHost.StartAsync(
            configureServices: static services =>
                services.Configure<TraconEgressOptions>(static options => options.AllowPrivateNetworkTargets = true),
            configureTracon: static tracon => tracon.UseMcp());
        await using var session = await Session.OpenAsync(browsers, host);

        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };

        using (var saved = await api.PutAsJsonAsync("api/mcp-servers/elicit", new { endpoint = server.Endpoint.ToString(), requiresApproval = false }))
        {
            saved.EnsureSuccessStatusCode();
        }

        using (var refreshed = await api.PostAsync("api/mcp-servers/refresh", content: null))
        {
            refreshed.EnsureSuccessStatusCode();
        }

        using (var agent = await api.PostAsJsonAsync(
                   "api/agents",
                   new
                   {
                       name = "elicit-agent",
                       instructions = "Greet the user.",
                       model = new { provider = ScriptedModels.ProviderName, model = ScriptedModels.Elicit },
                       toolNames = new[] { "elicit_ask_name" },
                   }))
        {
            agent.EnsureSuccessStatusCode();
        }

        await session.Page.GotoAsync($"{host.UiAddress}/playground/elicit-agent");

        await session.Page.GetByTestId("playground-input").FillAsync("greet me");
        await session.Page.GetByTestId("playground-send").ClickAsync();

        var card = session.Page.GetByTestId("input-card");
        await Expect(card).ToBeVisibleAsync();
        await Expect(card.GetByText(ElicitingMcpServer.Question, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(card.GetByText("This information goes to the “elicit” server.", new() { Exact = true })).ToBeVisibleAsync();

        // The one field the server declared, and nothing else.
        await Expect(card.GetByTestId("input-field-name")).ToBeVisibleAsync();
        await Expect(card.Locator("input, select, textarea")).ToHaveCountAsync(1);

        // A required field with no value cannot be sent.
        await Expect(card.GetByTestId("input-submit")).ToBeDisabledAsync();

        await card.GetByTestId("input-field-name").FillAsync("Ada");
        await card.GetByTestId("input-submit").ClickAsync();

        await Expect(session.Page.GetByText("hello Ada", new() { Exact = true })).ToBeVisibleAsync();
        server.Seen.ShouldBe(["asked", "asked", "accept:Ada"]);
    }

    [Fact]
    public async Task Playground_separates_the_iterations_of_a_looping_agent_with_a_divider()
    {
        // The native stream carries every iteration of a harness loop as one run of updates. The
        // loop.iteration-completed frame between them is what lets the screen draw where one iteration ends.
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        using var api = new HttpClient { BaseAddress = new Uri(host.UiAddress + "/") };

        using (var agent = await api.PostAsJsonAsync(
                   "api/agents",
                   new
                   {
                       name = "loop-agent",
                       instructions = "Write until the draft is done.",
                       model = new { provider = ScriptedModels.ProviderName, model = ScriptedModels.Looping },
                       harness = new
                       {
                           loop = new
                           {
                               criteria = new[] { new { kind = "completionMarker", marker = "ALL DONE" } },
                               maxIterations = 4,
                           },
                       },
                   }))
        {
            agent.EnsureSuccessStatusCode();
        }

        await session.Page.GotoAsync($"{host.UiAddress}/playground/loop-agent");

        await session.Page.GetByTestId("playground-input").FillAsync("write the episode");
        await session.Page.GetByTestId("playground-send").ClickAsync();

        var dividers = session.Page.GetByTestId("transcript-iteration");

        await Expect(dividers).ToHaveCountAsync(2);
        await Expect(dividers.First).ToHaveTextAsync("Iteration 1 · completionMarker asked for another iteration");
        await Expect(dividers.Last).ToHaveTextAsync("Iteration 2 · the loop stopped");

        // The update the loop sends between two iterations carries the feedback it gives the model back. It is a
        // muted note of its own under the first divider, not the first words of the next answer.
        var note = session.Page.GetByTestId("transcript-feedback");

        await Expect(note).ToHaveCountAsync(1);
        await Expect(note.GetByText("Feedback to the model", new() { Exact = true })).ToBeVisibleAsync();

        // Exact: the answer is a paragraph with nothing in front of it.
        await Expect(session.Page.GetByText(ScriptedModels.LoopingAnswer, new() { Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Playground_voice_mode_opens_microphone_and_shows_transcript()
    {
        // 🚨 Runs with a fake media device (BrowserFixture flags). There is no
        // real microphone; Chromium generates a fixed tone and the client's
        // VAD counts it as speech.
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        // The commit below waits for audio: see CountAudioFrames.
        var audioFramesSent = CountAudioFrames(session.Page);

        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");

        await session.Page.GetByTestId("voice-mode").ClickAsync();
        await session.Page.GetByTestId("voice-toggle").ClickAsync();

        // 🚨 The bounds on this flow are deliberately generous and are NOT a
        // performance budget: they exist so a broken voice path reports instead of
        // hanging. This is the slowest chain in the suite — handshake, fake audio
        // device, commit, server round trip — and under a loaded full-solution run
        // the 30 s transcript wait ran out while the browser was still waiting for
        // CPU. A bound that only holds on an idle machine is a machine assumption.
        //
        // Once the handshake completes the server sends `ready` and the panel starts listening.
        await Expect(session.Page.GetByTestId("voice-meter")).ToBeVisibleAsync(new() { Timeout = 60_000 });

        // 🚨 Silence detection CANNOT be used here: Chromium's fake device
        // produces a continuous tone and never goes quiet. The manual commit
        // button is already a real need (noisy environment, push-to-talk) and
        // the test uses it.
        var commit = session.Page.GetByTestId("voice-commit");
        await Expect(commit).ToBeVisibleAsync(new() { Timeout = 60_000 });
        await WaitUntil.TrueAsync(
            () => audioFramesSent() > 0,
            "the recorder to send its first audio chunk",
            TimeSpan.FromSeconds(60));
        await commit.ClickAsync();

        var transcript = session.Page.GetByTestId("voice-transcript");
        await Expect(transcript).ToBeVisibleAsync(new() { Timeout = 60_000 });

        // The resolved text comes from the server; the fake provider returns a fixed response.
        await Expect(transcript.GetByText("where is my order").First).ToBeVisibleAsync(new() { Timeout = 60_000 });

        // Audio is NOT stored by default; the recording notice must not appear.
        await Expect(session.Page.GetByTestId("voice-recording-notice")).ToHaveCountAsync(0);
    }

    /// <summary>
    /// The caller stops the agent while it speaks: the button is there only then, the turn is marked as interrupted, and the panel
    /// listens again, so a new turn can start at once.
    /// </summary>
    [Fact]
    public async Task Playground_voice_interrupt_stops_the_answer_and_the_panel_listens_again()
    {
        // A synthesizer that sends the first bytes and then waits for the cancellation holds the panel in its speaking state
        // for as long as the test needs; an answer that ends on its own would race the click.
        await using var host = await UiHost.StartAsync(
            configureTracon: static builder => builder.Services.AddSingleton<ISpeechSynthesizer>(new EndlessSynthesizer()));
        await using var session = await Session.OpenAsync(browsers, host);

        var audioFramesSent = CountAudioFrames(session.Page);

        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");
        await session.Page.GetByTestId("voice-mode").ClickAsync();
        await session.Page.GetByTestId("voice-toggle").ClickAsync();

        // The bounds are as generous as in the test above, and for the same reason.
        var commit = session.Page.GetByTestId("voice-commit");
        await Expect(commit).ToBeVisibleAsync(new() { Timeout = 60_000 });
        await Expect(session.Page.GetByTestId("voice-interrupt")).ToHaveCountAsync(0);
        await WaitUntil.TrueAsync(
            () => audioFramesSent() > 0,
            "the recorder to send its first audio chunk",
            TimeSpan.FromSeconds(60));
        await commit.ClickAsync();

        var interrupt = session.Page.GetByTestId("voice-interrupt");
        await Expect(interrupt).ToBeVisibleAsync(new() { Timeout = 60_000 });
        await interrupt.ClickAsync();

        await Expect(session.Page.GetByTestId("voice-transcript").GetByText("(interrupted)", new() { Exact = true })).ToBeVisibleAsync(new() { Timeout = 60_000 });
        await Expect(interrupt).ToHaveCountAsync(0);
        await Expect(commit).ToBeVisibleAsync(new() { Timeout = 60_000 });
    }

    /// <summary>
    /// The voice tests commit only once audio left the browser. A loaded machine hands the recorder's first audio over
    /// late, so the recorder here holds its first chunks back: a wait that anything else satisfies commits too early,
    /// and the turn never starts.
    /// </summary>
    [Fact]
    public async Task Playground_voice_turn_is_committed_after_audio_when_the_recorder_starts_late()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.AddInitScriptAsync(
            """
            const Native = window.MediaRecorder;
            window.MediaRecorder = class extends Native {
                set ondataavailable(handler) {
                    let chunks = 0;
                    super.ondataavailable = (event) => { if (++chunks > 4) handler(event); };
                }
            };
            """);

        var audioFramesSent = CountAudioFrames(session.Page);

        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");
        await session.Page.GetByTestId("voice-mode").ClickAsync();
        await session.Page.GetByTestId("voice-toggle").ClickAsync();

        var commit = session.Page.GetByTestId("voice-commit");
        await Expect(commit).ToBeVisibleAsync(new() { Timeout = 60_000 });
        await WaitUntil.TrueAsync(
            () => audioFramesSent() > 0,
            "the recorder to send its first audio chunk",
            TimeSpan.FromSeconds(60));
        await commit.ClickAsync();

        await Expect(session.Page.GetByTestId("voice-transcript").GetByText("where is my order").First)
            .ToBeVisibleAsync(new() { Timeout = 60_000 });
    }

    /// <summary>Counts the audio frames the page sends on its voice socket.</summary>
    /// <remarks>
    /// A commit that reaches the server before any audio closes nothing: the server answers <c>idle</c>, the panel goes
    /// back to listening and the turn a test waits for never comes. Playwright fills <c>Binary</c> for a text frame too,
    /// so a frame is audio only when it has no <c>Text</c>; otherwise the <c>start</c> message counts.
    /// </remarks>
    private static Func<int> CountAudioFrames(IPage page)
    {
        var sent = 0;
        page.WebSocket += (_, socket) => socket.FrameSent += (_, frame) =>
        {
            if (frame.Text is null)
            {
                Interlocked.Increment(ref sent);
            }
        };

        return () => Volatile.Read(ref sent);
    }

    /// <summary>Speaks until it is cancelled.</summary>
    private sealed class EndlessSynthesizer : ISpeechSynthesizer
    {
        public string ProviderName => "endless-speech";

        public int MaxCharactersPerRequest => 5000;

        public ValueTask<SpeechAudio> SynthesizeAsync(SpeechRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeStreamingAsync(
            SpeechRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new byte[] { 0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00 };

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // delay: simulated
        }

        public ValueTask<IReadOnlyList<VoiceDescriptor>> ListVoicesAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<VoiceDescriptor>>([]);
    }

    [Fact]
    public async Task Playground_stream_arrives_and_tool_card_fills_in()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        await session.Page.GotoAsync($"{host.UiAddress}/playground/support");

        await session.Page.GetByTestId("playground-input").FillAsync("where is ORD-7");
        await session.Page.GetByTestId("playground-send").ClickAsync();

        // The tool card is created when a real FunctionCallContent arrives.
        var card = session.Page.GetByTestId("tool-card").First;

        await Expect(card).ToBeVisibleAsync();
        await Expect(card.GetByText("get_order_status")).ToBeVisibleAsync();
        await Expect(card.GetByText("done")).ToBeVisibleAsync();

        // The model response streams in after the tool result.
        await Expect(session.Page.GetByText("Echo: where is ORD-7")).ToBeVisibleAsync();

        // Bridge to the run record: the first SSE frame carries the run id.
        await Expect(session.Page.GetByRole(AriaRole.Link, new() { NameRegex = RunLinkPattern }).First).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Playground_file_upload_shows_preview_and_run_continues()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        var pngPath = Path.Combine(Path.GetTempPath(), $"tracon-e2e-{Guid.NewGuid():N}.png");

        // 8-byte PNG signature plus a little padding: a valid signature is
        // enough to pass the magic-byte check, a full PNG body is not needed.
        await File.WriteAllBytesAsync(
            pngPath,
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0]);

        try
        {
            await session.Page.GotoAsync($"{host.UiAddress}/playground/support");

            // BUG-S4-011: `img-src` did not carry blob:, so the thumbnail
            // preview (`useAttachmentPreview`) silently disappeared
            // (`img.naturalWidth=0`). The chip being visible does NOT catch
            // this; verify with the CSP violation event that the browser
            // really allowed the object URL to load.
            await session.Page.EvaluateAsync(
                """
                () => {
                    window.__cspViolations = [];
                    document.addEventListener('securitypolicyviolation', (event) => {
                        window.__cspViolations.push(event.violatedDirective);
                    });
                }
                """);

            await session.Page.GetByTestId("attachment-input").SetInputFilesAsync(pngPath);

            var chip = session.Page.GetByTestId("attachment-chip").First;
            await Expect(chip).ToBeVisibleAsync();
            await Expect(chip.GetByText(Path.GetFileName(pngPath))).ToBeVisibleAsync();

            var hadCspViolation = await session.Page.EvaluateAsync<bool>(
                """
                () => new Promise((resolve) => {
                    if (window.__cspViolations.length > 0) { resolve(true); return; }
                    setTimeout(() => resolve(window.__cspViolations.length > 0), 500);
                })
                """);
            hadCspViolation.ShouldBeFalse();

            await session.Page.GetByTestId("playground-input").FillAsync("describe this image");
            await session.Page.GetByTestId("playground-send").ClickAsync();

            // The attachment reference also stays in the turn as a small submission preview.
            await Expect(session.Page.GetByTestId("attachment-chip").First).ToBeVisibleAsync();
            await Expect(session.Page.GetByText("Echo: describe this image")).ToBeVisibleAsync();
        }
        finally
        {
            File.Delete(pngPath);
        }
    }

    [Fact]
    public async Task Playground_renders_a_parameter_form_and_blocks_send_until_required_values_are_filled()
    {
        await using var host = await UiHost.StartAsync();
        await using var session = await Session.OpenAsync(browsers, host);

        using var client = new HttpClient { BaseAddress = new Uri(host.BaseAddress) };

        using (var created = await client.PostAsJsonAsync(
            $"{host.Prefix}/api/agents",
            new
            {
                name = "param-e2e",
                instructions = "Hello {{customer}}!",
                model = new { provider = ScriptedModels.ProviderName, model = ScriptedModels.Default },
                parameters = new[]
                {
                    new { name = "customer", kind = "Text", required = true },
                },
            }))
        {
            created.EnsureSuccessStatusCode();
        }

        await session.Page.GotoAsync($"{host.UiAddress}/playground/param-e2e");

        await Expect(session.Page.GetByTestId("playground-parameters")).ToBeVisibleAsync();

        var sendButton = session.Page.GetByTestId("playground-send");

        await session.Page.GetByTestId("playground-input").FillAsync("hi there");

        // The required "customer" value is still empty: send stays blocked
        // even though the message itself is non-empty.
        await Expect(sendButton).ToBeDisabledAsync();

        await session.Page.GetByLabel("customer").FillAsync("Acme");

        await Expect(sendButton).ToBeEnabledAsync();

        await sendButton.ClickAsync();

        await Expect(session.Page.GetByText("Echo: hi there")).ToBeVisibleAsync();
    }
}
