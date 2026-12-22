namespace Tracon.Core.UnitTests.Recording;

/// <summary>
/// The frame ids of a run stream follow the order on the wire, whichever flow writes: a frame whose write is held
/// back holds the next frame back too.
/// </summary>
public sealed class FrameSequenceTests
{
    [Fact]
    public async Task A_frame_is_not_written_while_an_earlier_one_is_still_being_written()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new List<long>();
        await using var frames = new FrameSequence(async (id, _, _, _) =>
        {
            if (id == 0)
            {
                await held.Task;
            }

            lock (written)
            {
                written.Add(id);
            }
        });

        var first = frames.WriteAsync("update", "1", TestContext.Current.CancellationToken).AsTask();
        var second = frames.WriteAsync("custom", "2", TestContext.Current.CancellationToken).AsTask();

        second.IsCompleted.ShouldBeFalse("the gate holds the second frame until the first is on the wire");
        held.SetResult();
        await Task.WhenAll(first, second);

        written.ShouldBe([0L, 1L]);
    }

    [Fact]
    public async Task Disposing_waits_for_the_frame_being_written()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new FrameSequence((_, _, _, _) => held.Task);
        var writing = frames.WriteAsync("custom", "1", TestContext.Current.CancellationToken).AsTask();

        var disposing = frames.DisposeAsync().AsTask();

        disposing.IsCompleted.ShouldBeFalse("a signal given up on still holds the gate");
        held.SetResult();
        await Task.WhenAll(writing, disposing);
    }

    [Fact]
    public async Task A_cancelled_write_takes_no_id()
    {
        var written = new List<long>();
        await using var frames = new FrameSequence((id, _, _, _) =>
        {
            written.Add(id);

            return Task.CompletedTask;
        });

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(async () => await frames.WriteAsync("update", "1", cancelled.Token));
        await frames.WriteAsync("update", "2", TestContext.Current.CancellationToken);

        written.ShouldBe([0L]);
    }
}
