using System.Text.Json;
using CommunityToolkit.VectorData.PgVector;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation.Quality;
using Microsoft.Extensions.VectorData;
using OpenAI;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Tracon;

namespace Tracon.Api;

// Demo workflows, functions, and helper builders.
internal static partial class DemoCatalogRegistration
{
    private static void AddDemoWorkflows(
        ITraconBuilder tracon,
        ModelBinding model,
        bool openAiEnabled,
        WebApplicationBuilder builder)
    {
        _ = (model, openAiEnabled, builder);
        // The same graph with a time limit on the request. A run that waits for a
        // person keeps its request, checkpoints and input until somebody answers; a limit lets a
        // request nobody answers close its run, so retention can release what it kept. The limit
        // is two minutes here on purpose, so the expiry can be watched: GET /api/workflows/requests
        // shows 'expiresAt', and two minutes later the run is Failed with the error type
        // WorkflowRequestExpired. A real workflow would allow hours or days.
        tracon.AddWorkflow(
            "summarize-and-approve-timed",
            static services => BuildSummarizeAndApprove(services, "summarize-and-approve-timed"),
            static options =>
            {
                options.Description = "Summarizes text, then waits two minutes for an approval to publish. Defined in code.";
                options.RequestTimeout = TimeSpan.FromMinutes(2);
            });

        // A graph with a way BACK and a human gate: a writer agent, a code check of its draft, a
        // human review that can send the draft back with a note (a bounded loop), then three media nodes behind the
        // approval. The graph is built with WorkflowBuilder in ReviewAndReviseWorkflow.cs and takes its steps from
        // GetWorkflowAgentStep and GetWorkflowFunction, so the writer and the nodes have the timeout, retry, budget
        // gate, concurrency limit, cost line and strict settings a stored chain has. The run's parameters are the
        // production's identity (productionId) and the language. Start it queued and answer the review:
        //
        //   POST /tracon/api/workflows/review-and-revise/run   (Prefer: respond-async)
        //   {"message":"start","parameters":{"productionId":"p-1","language":"en"}}
        //   GET  /tracon/api/workflows/requests?state=pending
        //   POST /tracon/api/workflows/runs/{runId}/respond
        //   {"requestId":"...","data":{"approved":false,"note":"Make it shorter."}}
        //
        // A brief that contains "#long" makes the first draft fail the code check and go back to the writer on its own.
        // The request limit and the run timeout can be changed to watch the expiry and the startup check:
        //   Tracon:Demo:ReviewAndRevise:RequestTimeout=00:01:00   (a review nobody answers fails the run in a minute)
        //   Tracon:Demo:ReviewAndRevise:RunTimeout=02:00:00       (above Tracon:Workflows:MaxRunTimeout: the host does not start)
        //   Tracon:Demo:ReviewAndRevise:RenderSeconds=30          (a render long enough to stop the process in the middle of it)
        tracon.AddReviewAndRevise(
            openAiEnabled
                ? model with
                {
                    ResponseFormat = new AgentResponseFormat
                    {
                        Kind = AgentResponseFormatKind.JsonSchema,
                        SchemaName = "episode_script",
                        Schema = JsonDocument.Parse(
                            """
                            {
                              "type": "object",
                              "properties": { "title": { "type": "string" }, "script": { "type": "string" } },
                              "required": ["title", "script"],
                              "additionalProperties": false
                            }
                            """).RootElement.Clone(),
                    },
                }
                : new ModelBinding { Provider = "echo", Model = EchoModelProvider.EchoWriterModel },
            requestTimeout: builder.Configuration.GetValue<TimeSpan?>("Tracon:Demo:ReviewAndRevise:RequestTimeout") ?? TimeSpan.FromHours(1),
            runTimeout: builder.Configuration.GetValue<TimeSpan?>("Tracon:Demo:ReviewAndRevise:RunTimeout") ?? TimeSpan.FromMinutes(5),
            renderSeconds: builder.Configuration.GetValue<int?>("Tracon:Demo:ReviewAndRevise:RenderSeconds") ?? 2);


        // A code function usable as a workflow node. AddWorkflowFunction
        // registers the function by NAME; a Sequential definition's `nodes` list can
        // then mix it in with catalog agents (only the name crosses into the
        // definition, the body always lives in code - the same shape
        // AgentDefinition.ToolNames already uses for tools). This particular node
        // makes NO model call - it demonstrates the feature's own motivation: a real
        // pipeline has steps (formatting, counting, file I/O) that are not AI calls
        // and previously could not enter a workflow graph at all.
        //
        // A workflow whose "nodes" field uses this function is a stored definition
        // like any agent-only Sequential workflow, just with a function mixed in:
        // AddWorkflow() is for a free-form graph defined ENTIRELY in code. Build it in
        // the console (Workflows > New workflow > Add function) or save it over HTTP
        // with PUT /tracon/api/workflows/{name}.
        tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>(
            "word-count",
            static _ => (messages, _, _) =>
            {
                var text = messages.LastOrDefault(static message => !string.IsNullOrWhiteSpace(message.Text))?.Text
                           ?? string.Empty;
                var count = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

                return new ValueTask<List<ChatMessage>>([new ChatMessage(ChatRole.User, $"{text}\n\n(word count: {count})")]);
            },
            static options =>
            {
                options.Description = "Appends a word count to the incoming text. Runs no model call.";

                // A host that sets Tracon:AgentGraph:MaxTotalCost or MaxDuration stops a function node
                // from STARTING once the tree has spent it. This node spends nothing, so it may
                // still run after a costly one - say, a step that stores what the budget has just paid
                // for. The exemption is the node's code's to give; an operator cannot set it.
                options.StartsWhenBudgetIsSpent = true;
            });

        // Parameter values reach a workflow's steps. A stored workflow declares a
        // `parameters` schema (PUT /tracon/api/workflows/podcast); a run supplies
        // values, and each agent step binds the ones ITS OWN schema names into its
        // instructions. A workflow defined in code declares its schema in its registration
        // (WorkflowRegistrationOptions.Parameters; see review-and-revise below).
        //
        //   podcast-writer  - {{tone}}, required
        //   podcast-editor  - {{tone}} (default "plain") and {{voice}} (default "alloy")
        //   narrate         - a function node that reads the run's values with
        //                     context.GetRunParameters() and prefixes the "voice"
        //
        // The two agents answer with the instructions they were bound with, so the
        // effect of a value is visible without a real model. They exist only while the
        // local echo provider is the model (no OpenAI key configured).
        tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>(
            "narrate",
            static _ => (messages, context, _) =>
            {
                var voice = context.GetRunParameters().GetValueOrDefault("voice", "plain");
                var text = messages.LastOrDefault(static message => !string.IsNullOrWhiteSpace(message.Text))?.Text
                           ?? string.Empty;

                return new ValueTask<List<ChatMessage>>([new ChatMessage(ChatRole.User, $"[{voice}] {text}")]);
            },
            "Prefixes the text with the run's 'voice' parameter. Runs no model call.");

        // A function with SETTINGS. The function's code declares the shape
        // (SpeakSettings); an operator writes values for it on the workflow's node, in the
        // console or over HTTP, so ONE registration serves several workflows with a
        // different voice in each:
        //
        //   PUT /tracon/api/workflows/narrated
        //   {"kind":"Sequential","nodes":[
        //     {"name":"support","kind":"Agent"},
        //     {"name":"speak","kind":"Function","settings":{"voice":"alloy","loudnessLufs":-14}}]}
        //
        // The settings are checked when the workflow is saved - an unknown field, a missing
        // "voice" or a value of the wrong type answers 400 naming the node and the member -
        // and again when a run starts. A change takes effect on the NEXT run. 🚨 Settings
        // are stored in the definition and shown to every reader of the workflow: never put a
        // secret in them. Name its configuration key instead (see SpeakSettings).
        //
        // 💰 A node reports what it spent beyond tokens: characters spoken, GPU
        // seconds, minutes of audio. Tracon does not price it: the node knows its provider's
        // rate and reports the AMOUNT. It joins the run's non-token total, which the budget,
        // the tenant's quota and the run.completed webhook count beside the token cost:
        //
        //   GET /tracon/api/runs/{runId}/usage      the items each node reported
        //   GET /tracon/api/runs/{runId}            "nonTokenCost" / "treeNonTokenCost"
        //
        // `speak` makes no sound, so it bills what the local "tone" engine would charge for the
        // same text (Tracon:Pricing:Voice:tone:tone-1) and says the quantity is an estimate.
        tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>, SpeakSettings>(
            "speak",
            static provider =>
            {
                var rates = TonePricing.From(provider);

                return async (messages, settings, context, cancellationToken) =>
                {
                    var text = messages.LastOrDefault(static message => !string.IsNullOrWhiteSpace(message.Text))?.Text
                               ?? string.Empty;

                    await context.ReportUsageAsync(rates.Characters(text.Length, isEstimated: true));

                    return
                    [
                        new ChatMessage(
                            ChatRole.User,
                            string.Create(
                                System.Globalization.CultureInfo.InvariantCulture,
                                $"{text}\n\n[spoken by {settings.Voice} at {settings.LoudnessLufs} LUFS]")),
                    ];
                };
            },
            static options => options.Description = "Pretends to read the text aloud: makes no sound and no model call, and reports the characters as an estimated, priced item. The voice and the loudness come from the node's settings.");

        // A SLOW step, for queued runs and their recovery. It stands in for a
        // render that takes minutes, so a run can be stopped halfway through it:
        //
        //   PUT /tracon/api/workflows/episode
        //   {"kind":"Sequential","nodes":[
        //     {"name":"word-count","kind":"Function"},
        //     {"name":"render","kind":"Function","settings":{"seconds":30}}]}
        //
        //   POST /tracon/api/workflows/episode/run   (Prefer: respond-async)
        //
        // Stop the process while the render waits, start it again, and with
        // Tracon:Workflows:ResumeInterruptedRuns on the job continues the run from the
        // checkpoint after word-count: a NEW run whose continuedFromRunId names the stopped
        // one. The render runs again, the step before it does not. It honours the run's
        // token, so a graceful stop ends it at once.
        tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>, RenderSettings>(
            "render",
            static _ => async (messages, settings, context, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.Seconds, 0, 3600)), cancellationToken).ConfigureAwait(false);

                // The seconds the render held a GPU. No amount: this host has no rate for it, so
                // the item is listed as "unpriced" and left out of every total - unknown, not free.
                await context.ReportUsageAsync(new ToolCallUsage
                {
                    Unit = "gpu-seconds",
                    Quantity = Math.Clamp(settings.Seconds, 0, 3600),
                    Provider = "local-gpu",
                });

                var text = messages.LastOrDefault(static message => !string.IsNullOrWhiteSpace(message.Text))?.Text
                           ?? string.Empty;

                return [new ChatMessage(ChatRole.User, $"{text}\n\n[rendered in {settings.Seconds} s]")];
            },
            static options => options.Description = "Pretends to render the text: waits the node's 'seconds' setting, makes no model call and reports the seconds as an unpriced GPU item.");

        // Two functions with a TIMEOUT of their own. `slow` waits ten seconds and
        // passes its token on, so its two-second timeout cancels it: the run ends Failed with
        // the error type workflow_function_timeout and no later node runs. A node can set its
        // own value, which wins over the registration's:
        //
        //   PUT /tracon/api/workflows/bounded
        //   {"kind":"Sequential","nodes":[
        //     {"name":"word-count","kind":"Function"},
        //     {"name":"slow","kind":"Function","timeout":"00:00:05"}]}
        //
        // `deaf` ignores its token, as a careless handler would: the run still stops waiting at
        // the timeout, the body keeps running in the background, and its late end is logged
        // ("returned ... past its timeout"). Pass the token on.
        tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>(
            "slow",
            static _ => async (messages, _, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);

                return messages;
            },
            static options =>
            {
                options.Description = "Waits ten seconds, honouring its token. Registered with a two-second timeout.";
                options.Timeout = TimeSpan.FromSeconds(2);
            });

        tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>>(
            "deaf",
            static _ => async (messages, _, _) =>
            {
                // Ignores its token on purpose; see the comment above.
                await Task.Delay(TimeSpan.FromSeconds(6), CancellationToken.None).ConfigureAwait(false);

                return messages;
            },
            static options =>
            {
                options.Description = "Waits six seconds and IGNORES its token. Registered with a two-second timeout.";
                options.Timeout = TimeSpan.FromSeconds(2);
            });

        // A function node that REALLY speaks, with the engine its settings name:
        //
        //   PUT /tracon/api/workflows/narrated-tone
        //   {"kind":"Sequential","nodes":[
        //     {"name":"support","kind":"Agent"},
        //     {"name":"synthesize","kind":"Function","settings":{"provider":"tone","voice":"high"}}]}
        //
        // The resolver is taken when the node is built - the service provider a node sees at
        // call time is not the host's. It checks the RUN's tenant, so a queued run is judged
        // by the tenant that queued it. A refusal fails the node and is not retried.
        tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>, SynthesizeSettings>(
            "synthesize",
            static provider =>
            {
                var speech = provider.GetRequiredService<ISpeechProviderResolver>();
                var attachments = provider.GetRequiredService<IAttachmentStore>();
                var rates = TonePricing.From(provider);

                return async (messages, settings, context, cancellationToken) =>
                {
                    var text = messages.LastOrDefault(static message => !string.IsNullOrWhiteSpace(message.Text))?.Text
                               ?? string.Empty;
                    var scope = TraconRunContext.Current
                        ?? throw new InvalidOperationException("The synthesize node runs only inside a Tracon run.");

                    var synthesizer = await speech.GetSynthesizerAsync(settings.Provider, cancellationToken);
                    var audio = await synthesizer.SynthesizeAsync(
                        new SpeechRequest { Text = text, VoiceId = settings.Voice },
                        cancellationToken);

                    // The synthesis is billed whether or not the attachment below is saved, so it
                    // is reported first. The engine's own count wins over the text's length.
                    await context.ReportUsageAsync(rates.Characters(
                        audio.CharactersBilled ?? text.Length,
                        isEstimated: audio.UsageSource != SpeechUsageSource.Provider,
                        provider: synthesizer.ProviderName,
                        model: audio.ModelId));

                    var saved = await attachments.SaveAsync(
                        new AttachmentContent
                        {
                            TenantId = scope.TenantId ?? "default",
                            SessionId = scope.SessionId,
                            RunId = scope.RunId,
                            FileName = "speech.wav",
                            MediaType = audio.MediaType,
                            Data = audio.Data,
                            CreatedBy = scope.AgentName,
                        },
                        cancellationToken);

                    return
                    [
                        new ChatMessage(
                            ChatRole.User,
                            string.Create(
                                System.Globalization.CultureInfo.InvariantCulture,
                                $"{text}\n\n[spoken by {synthesizer.ProviderName}: attachment {saved.Id}, {audio.Data.Length} bytes]")),
                    ];
                };
            },
            static options => options.Description = "Speaks the text with the speech synthesizer the node's settings name and saves the audio as an attachment.");

        // A function node that voices a DIALOGUE: each non-empty line of the last
        // message is one turn, and the voices in the settings take turns in order. With the
        // ElevenLabs key configured, the default synthesizer voices it:
        //
        //   PUT /tracon/api/workflows/two-voices
        //   {"kind":"Sequential","nodes":[
        //     {"name":"dialogue","kind":"Function","settings":{
        //        "voices":["onwK4e9ZLuTAKqWW03F9","TX3LPaxmHKxFdv7VOQHJ"],
        //        "modelId":"eleven_v4","languageCode":"tr","outputFormat":"pcm_24000",
        //        "includeTimestamps":true,
        //        "providerSettings":{"elevenlabs.stability":0.3}}}]}
        //
        //   POST /tracon/api/workflows/two-voices/run   {"message":"Merhaba.\nSelam."}
        //
        // With the Google key configured, the Gemini engine voices it: exactly two voices, no timestamps,
        // and the audio is a WAV file already:
        //
        //   {"name":"dialogue","kind":"Function","settings":{"provider":"gemini","voices":["Kore","Puck"]}}
        //
        // The capability comes from the resolver, after the run tenant's checks: there is no
        // container registration to call it past them. A request over the engine's limits, an
        // unknown provider setting or an engine that cannot voice a dialogue ("provider":"tone")
        // fails the node before any audio is made, and the message names the limit, the key or
        // the engine. Splitting a long script and joining the audio stay in this code: raw PCM
        // is wrapped in a WAV header here so the attachment store can keep it.
        tracon.AddWorkflowFunction<List<ChatMessage>, List<ChatMessage>, DialogueSettings>(
            "dialogue",
            static provider =>
            {
                var speech = provider.GetRequiredService<ISpeechProviderResolver>();
                var attachments = provider.GetRequiredService<IAttachmentStore>();
                var rates = TonePricing.From(provider);

                return async (messages, settings, context, cancellationToken) =>
                {
                    var text = messages.LastOrDefault(static message => !string.IsNullOrWhiteSpace(message.Text))?.Text
                               ?? string.Empty;
                    var scope = TraconRunContext.Current
                        ?? throw new InvalidOperationException("The dialogue node runs only inside a Tracon run.");

                    if (settings.Voices.Count == 0)
                    {
                        throw new TraconException("The dialogue node needs at least one voice in its settings.");
                    }

                    var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var turns = lines
                        .Select((line, index) => new SpeechDialogueTurn { Text = line, VoiceId = settings.Voices[index % settings.Voices.Count] })
                        .ToList();

                    var dialogue = await speech.GetDialogueSynthesizerAsync(settings.Provider, cancellationToken);
                    var result = await dialogue.SynthesizeDialogueAsync(
                        new SpeechDialogueRequest
                        {
                            Turns = turns,
                            ModelId = settings.ModelId,
                            LanguageCode = settings.LanguageCode,
                            OutputFormat = settings.OutputFormat,
                            IncludeTimestamps = settings.IncludeTimestamps,
                            ProviderSettings = settings.ProviderSettings ?? (IReadOnlyDictionary<string, System.Text.Json.JsonElement>)System.Collections.ObjectModel.ReadOnlyDictionary<string, System.Text.Json.JsonElement>.Empty,
                        },
                        cancellationToken);

                    // The dialogue is ONE synthesis: its result reports like a single voice's. When
                    // the settings name no model and the engine reports none, the price is looked up
                    // without a model - a price keyed by a model is then not found and the item is
                    // listed as unpriced, not priced at some other model's rate.
                    await context.ReportUsageAsync(rates.Characters(
                        result.Audio.CharactersBilled ?? text.Length,
                        isEstimated: result.Audio.UsageSource != SpeechUsageSource.Provider,
                        provider: dialogue.ProviderName,
                        model: result.Audio.ModelId ?? settings.ModelId));

                    var wav = PcmWave.Wrap(settings.OutputFormat, result.Audio.Data.Span);
                    var saved = await attachments.SaveAsync(
                        new AttachmentContent
                        {
                            TenantId = scope.TenantId ?? "default",
                            SessionId = scope.SessionId,
                            RunId = scope.RunId,
                            FileName = wav is null ? "dialogue.mp3" : "dialogue.wav",
                            MediaType = wav is null ? result.Audio.MediaType : "audio/wav",
                            Data = wav ?? result.Audio.Data,
                            CreatedBy = scope.AgentName,
                        },
                        cancellationToken);

                    var report = new System.Text.StringBuilder();
                    report.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"[dialogue by {dialogue.ProviderName}: attachment {saved.Id}, {saved.ByteSize} bytes, ");
                    report.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"{result.Audio.CharactersBilled} characters ({result.Audio.UsageSource}), model {result.Audio.ModelId ?? "provider default"}, ");
                    report.Append(System.Globalization.CultureInfo.InvariantCulture,
                        $"request {result.Audio.ProviderRequestId ?? "none"}]");

                    foreach (var segment in result.Segments ?? [])
                    {
                        report.Append(System.Globalization.CultureInfo.InvariantCulture,
                            $"\nturn {segment.TurnIndex} ({segment.VoiceId}): {segment.Start.TotalSeconds:0.00}-{segment.End.TotalSeconds:0.00} s");
                    }

                    return [new ChatMessage(ChatRole.User, report.ToString())];
                };
            },
            static options => options.Description = "Voices each line of the text as one turn of a dialogue, the voices taking turns, and saves the audio as an attachment.");

    }

    private static Workflow BuildSummarizeAndApprove(IServiceProvider services, string name)
    {
        var port = RequestPort.Create<string, bool>("publish-approval");

        var summarize = services.GetWorkflowAgent(
            name,
            "summarizer",
            "Summarizes incoming text in three bullet points.");

        // 🚨 A TRANSLATOR sits between the agent and the port. The agent host
        // emits `List<ChatMessage>`, but the port expects `string`; if the two
        // are connected directly, the port is called but CANNOT PROCESS the
        // message and produces no request - the run silently "completes"
        // without producing output. Measured: the port was called three
        // times with zero RequestInfoEvent.
        var ask = ExecutorBindingExtensions.BindAsExecutor(
            static (List<ChatMessage> messages) =>
                "Should this summary be published?" + Environment.NewLine + Environment.NewLine +
                (messages.LastOrDefault(static message => !string.IsNullOrWhiteSpace(message.Text))?.Text
                 ?? string.Empty),
            id: "approval-question");

        // 🚨 The output type is declared from the HANDLER'S RETURN TYPE. A
        // handler whose body calls YieldOutputAsync but has no return value
        // declares no output type, and at runtime it fails with
        // "Cannot output object of type ... Expecting one of []" (measured).
        var publish = ExecutorBindingExtensions.BindAsExecutor(
            static (bool approved) => approved
                ? "Summary published."
                : "Publication canceled; summary kept in the archive.",
            id: "publish");

        // Bindings are set up ONCE and reused: each call would otherwise
        // produce a new object, and the edges would appear connected to two
        // separate nodes instead of the same one.
        // 🚨 `ForwardIncomingMessages` is turned off. When on, the agent host
        // forwards both the incoming message and its own response downstream;
        // the next node then runs TWICE and produces two separate pending
        // requests instead of one approval. Measured: in a real run,
        // `/requests` returned two records.
        var summarizeBinding = new AIAgentBinding(
            summarize,
            new AIAgentHostOptions
            {
                EmitAgentResponseEvents = true,
                EmitAgentUpdateEvents = true,
                ForwardIncomingMessages = false,
            });
        var portBinding = port.BindAsExecutor(allowWrappedRequests: false);

        return new WorkflowBuilder(summarizeBinding)
            .AddEdge(summarizeBinding, ask)
            .AddEdge(ask, portBinding)
            .AddEdge(portBinding, publish)
            .WithOutputFrom(publish)
            .WithName(name)
            .Build();
    }

    /// <summary>
    /// The agent names the sample exposes over <paramref name="surface"/>.
    /// </summary>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="surface">Either <c>Mcp</c> or <c>A2A</c>.</param>
    /// <returns>The configured names, or the sample's own default.</returns>
    /// <remarks>
    /// Reads <c>Tracon:Demo:ExposedAgents:{surface}</c> as a comma-separated list.
    /// The default is <c>summarizer</c>, the one agent this sample publishes: it
    /// carries no approval-requiring tool, so the startup guard lets it through.
    /// </remarks>
}
