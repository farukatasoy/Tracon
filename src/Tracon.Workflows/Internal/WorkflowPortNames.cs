using System.Globalization;
using Microsoft.Agents.AI.Workflows;

namespace Tracon;

/// <summary>
/// Refuses a workflow graph whose request ports have names longer than every store can hold.
/// </summary>
/// <remarks>
/// <para>
/// A port's name is stored with each request the port publishes, and it is part of the request's id, which goes back to
/// Microsoft Agent Framework with the answer. The narrowest store (SQL Server) holds
/// <see cref="ExternalKeyWidth.MaxLength"/> characters and refuses a longer one. The name is chosen by the code that
/// builds the graph, not by a client, so a name that is too long is a mistake in that code: the graph is refused when it is
/// built, before the run publishes a request or writes a row, the same way on every store.
/// </para>
/// <para>
/// Two kinds of port are checked. A <see cref="RequestPort"/> node is listed by <c>Workflow.ReflectPorts()</c>. The host of
/// an agent opens two ports of its own when it runs, <c>{executor id}_UserInput</c> for tool approvals and
/// <c>{executor id}_FunctionCall</c> for unanswered function calls, and <c>ReflectPorts()</c> does not list them (measured
/// with Microsoft Agent Framework 1.28.0); their names are derived from the executor id, and the executor id of an agent
/// carries the agent's name, which a workflow defined in code can make as long as it likes.
/// </para>
/// </remarks>
internal static class WorkflowPortNames
{
    /// <summary>The suffix of the port an agent host opens for tool approvals.</summary>
    internal const string UserInputSuffix = "_UserInput";

    /// <summary>The suffix of the port an agent host opens for unanswered function calls; the longer of the two.</summary>
    internal const string FunctionCallSuffix = "_FunctionCall";

    /// <summary>The names of the framework's executors that host an agent and open the two ports.</summary>
    private static readonly string[] AgentHostExecutorTypes = ["AIAgentHostExecutor", "HandoffAgentExecutor"];

    /// <summary>Refuses <paramref name="workflow"/> when one of its ports has a name over the limit.</summary>
    /// <param name="workflowName">The name of the workflow, for the message.</param>
    /// <param name="workflow">The built graph.</param>
    /// <exception cref="TraconException">A port name is longer than <see cref="ExternalKeyWidth.MaxLength"/>.</exception>
    public static void Check(string workflowName, Workflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);

        foreach (var port in workflow.ReflectPorts().Keys)
        {
            if (port.Length > ExternalKeyWidth.MaxLength)
            {
                throw new TraconException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Workflow '{workflowName}' cannot run: the name of its request port '{port}' is {port.Length} characters long, and a port name is at most {ExternalKeyWidth.MaxLength}. Give the port a shorter name."));
            }
        }

        foreach (var (id, binding) in workflow.ReflectExecutors())
        {
            if (!HostsAnAgent(binding))
            {
                continue;
            }

            var port = id + FunctionCallSuffix;

            if (port.Length > ExternalKeyWidth.MaxLength)
            {
                throw new TraconException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Workflow '{workflowName}' cannot run: the agent node '{id}' opens the port '{port}', which is {port.Length} characters long, and a port name is at most {ExternalKeyWidth.MaxLength}. Give the agent a shorter name."));
            }
        }
    }

    private static bool HostsAnAgent(ExecutorBinding binding)
        => binding is AIAgentBinding
            || Array.IndexOf(AgentHostExecutorTypes, binding.ExecutorType.Name) >= 0;
}
