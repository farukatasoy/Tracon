using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Marks a tool that needs approval and that the framework's loop of a harness agent is given, in a run that skipped
/// <see cref="ToolGovernanceAgent"/>: only such a tool can be asked about.
/// </summary>
/// <remarks>
/// <para>
/// The loop answers an approval with its own list of tools. A tool that a ring adds below the loop is not in that list,
/// also when it already runs under the tool chain, and would come back as "not found" after a person approved it. The
/// mark travels with the tool, so the ring inside the model pipeline tells the two apart without any state of the run.
/// </para>
/// <para>It changes nothing about the call: the chain stays where it is, under the mark.</para>
/// </remarks>
/// <param name="innerFunction">The tool.</param>
internal sealed class HarnessLoopFunction(AIFunction innerFunction) : DelegatingAIFunction(innerFunction);
