namespace Tracon.Tests.Differential;

/// <summary>
/// Run sequences a generator reaches only by luck, written out. Each one has a single answer in the specification, and runs
/// through the model and the driver a generated sequence does.
/// </summary>
/// <remarks>
/// The newest run of a label value breaks a tie of start times with the run identifier, so it needs several runs of one value
/// that start at the same instant, and an identifier order that differs between two stores: a generated sequence of at most
/// thirty random steps draws that rarely (800 of them did not find a store that orders identifiers by their bytes). The
/// driver makes new identifiers for every replay, so replaying the plan several times draws several orders.
/// </remarks>
internal static class RunDirectedPlans
{
    private static readonly DateTimeOffset Start = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);

    private static readonly RunUniverse Universe = new(
        RunIds: [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()],
        HomeTenants: [0, 0, 0],
        Tenants: ["directed-a"],
        Agents: ["directed-agent"],
        Users: ["directed-user"],
        Sessions: ["directed-session"],
        LabelSets: [[KeyValuePair.Create("contentId", "c-1")]],
        Models: ["directed-model"],
        Texts: ["directed-text"]);

    /// <summary>
    /// Three runs of one label value start at the same instant. The newest run of the value is the one whose identifier is
    /// the largest as text, which the driver makes the run of the largest slot, in every store.
    /// </summary>
    public static RunPlan NewestRunOfEqualStarts { get; } = new(
        Universe,
        [
            StartRun(0),
            StartRun(1),
            StartRun(2),
            new LatestRunsStep(0, null, [], null, null, 0, false, null, 0, 10),
            new LatestRunsStep(0, null, [RunStatus.Running], null, null, 0, true, null, 0, 1),
        ]);

    private static StartRunStep StartRun(int slot)
        => new(0, slot, new RunStartSpec(0, RunStatus.Running, Start, false, null, 0, null, null, false));
}
