namespace Tracon;

/// <summary>
/// Thrown by a recorded agent run whose row was cancelled before the run began: the store left the row cancelled
/// (<see cref="IRunStore.StartRunAsync"/>), and the run did not start.
/// </summary>
/// <remarks>
/// <para>
/// A queued run's job can be cancelled on an instance that does not hold the run, after a worker took the job and before
/// the worker opened the row. That instance closes the row and tells the sinks; the worker's run then must not call the
/// model or a tool. Nothing of the run is written and nobody is told a second time: the end on record is the canceller's.
/// </para>
/// <para>
/// An <see cref="OperationCanceledException"/>, because the run was cancelled: a caller that does not know this type treats
/// it as a cancelled run. The job handlers that open a queued run under its own id catch it and return, so the job is not
/// tried again.
/// </para>
/// </remarks>
internal sealed class RunStartRefusedException : OperationCanceledException
{
    /// <summary>Creates the exception for a run.</summary>
    /// <param name="runId">The run whose row was cancelled.</param>
    public RunStartRefusedException(Guid runId)
        : base($"Run '{runId}' was cancelled before it started; it does not start.")
        => RunId = runId;

    /// <summary>Creates the exception with no run named.</summary>
    public RunStartRefusedException()
        : base("The run was cancelled before it started; it does not start.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public RunStartRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public RunStartRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Gets the run whose row was cancelled.</summary>
    public Guid RunId { get; }
}
