namespace Tracon.Mcp.UnitTests;

/// <summary>
/// A connection keeps its client open until every call that follows a task has let go of it, the requests the call sends
/// after it gave up included.
/// </summary>
public sealed class McpOpenCallsTests
{
    [Fact]
    public async Task Closing_waits_until_every_call_has_let_go_and_its_last_request_has_ended()
    {
        var calls = new McpOpenCalls();
        var lease = calls.Enter();
        var cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var closing = calls.DisposeAsync().AsTask();

        calls.Closing.IsCancellationRequested.ShouldBeTrue("the calls are told first");
        closing.IsCompleted.ShouldBeFalse("a call still holds the connection");

        lease.LeaveBehind(cancel.Task);
        lease.Release();

        lease.Released.IsCompleted.ShouldBeFalse("the call's last request is still on the way");

        cancel.SetResult();

        await closing.WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_call_that_has_let_go_does_not_hold_closing_back()
    {
        var calls = new McpOpenCalls();
        calls.Enter().Release();

        await calls.DisposeAsync().AsTask().WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
        await calls.DisposeAsync().AsTask().WaitAsync(WaitUntil.DefaultTimeout, TestContext.Current.CancellationToken);
    }
}
