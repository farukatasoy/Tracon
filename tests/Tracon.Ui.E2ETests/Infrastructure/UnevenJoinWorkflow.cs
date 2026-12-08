using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace Tracon.Ui.E2ETests.Infrastructure;

/// <summary>
/// A graph whose join waits on branches of different length, with executor ids
/// longer than a default node box holds.
/// </summary>
/// <remarks>
/// One step fans out to four branches. Three end at the join right away; one
/// passes through a second step first. A drawing that places the join by its
/// shortest branch puts it in the same column as that second step and draws the
/// plain edge between them as a loop. The long ids catch a drawing that cuts its
/// labels. There is no model call: only the drawing is under test.
/// </remarks>
internal static class UnevenJoinWorkflow
{
    /// <summary>The workflow's name.</summary>
    public const string Name = "uneven-join";

    /// <summary>Builds the graph.</summary>
    public static Workflow Build()
    {
        var plan = ExecutorBindingExtensions.BindAsExecutor<List<ChatMessage>, string>(
            static messages => messages.LastOrDefault()?.Text ?? string.Empty,
            id: "plan-the-article-from-its-subject");

        static ExecutorBinding Step(string id) =>
            ExecutorBindingExtensions.BindAsExecutor<string, string>(static text => text, id: id);

        var assessment = Step("write-the-assessment-questions");
        var image = Step("draw-the-header-image");
        var script = Step("write-the-podcast-script");
        var qa = Step("answer-the-common-questions");
        var audio = Step("speak-the-podcast-script-aloud-from-an-earlier-run");
        var finalize = Step("finalize-and-publish-the-article");

        return new WorkflowBuilder(plan)
            .AddEdge(plan, assessment)
            .AddEdge(plan, image)
            .AddEdge(plan, script)
            .AddEdge(plan, qa)
            .AddEdge(assessment, finalize)
            .AddEdge(image, finalize)
            .AddEdge(qa, finalize)
            .AddEdge(script, audio)
            .AddEdge(audio, finalize)
            .WithOutputFrom(finalize)
            .WithName(Name)
            .Build();
    }
}
