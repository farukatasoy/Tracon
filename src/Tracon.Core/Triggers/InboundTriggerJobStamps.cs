namespace Tracon;

/// <summary>
/// What an inbound trigger's dispatcher puts on the job it queues besides the work itself: who the run is attributed to and
/// the lane the host mapped a workflow to.
/// </summary>
/// <remarks>
/// Both are optional registrations the container answers with <see langword="null"/> when nobody made one. They travel
/// together so the dispatcher's constructor does not grow a parameter for each of them.
/// </remarks>
/// <param name="Attribution">Reads the accept request's user and labels, which the queued run carries; <see langword="null"/> queues it unattributed.</param>
/// <param name="WorkflowLanes">Names the lane the host maps a workflow to; <see langword="null"/> queues a workflow job in the default lane.</param>
internal sealed record InboundTriggerJobStamps(IRunAttributionContext? Attribution = null, IWorkflowLaneSource? WorkflowLanes = null);
