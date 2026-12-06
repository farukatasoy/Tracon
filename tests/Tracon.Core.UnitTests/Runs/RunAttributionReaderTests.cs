namespace Tracon.Core.UnitTests.Runs;

/// <summary>
/// An open <see cref="AmbientRunAttributionScope"/> wins over a registered <see cref="IRunAttributionContext"/>, whole and
/// whether or not it names a user.
/// </summary>
/// <remarks>
/// A host that registers its own context reads its identity pipeline; outside a request that pipeline may answer with a
/// fixed service identity. A queued, scheduled or continued run opens the scope with the identity of whoever started the
/// work, and every read (the run row, the quota, tool authorization, session ownership) must see that one.
/// </remarks>
public sealed class RunAttributionReaderTests
{
    private static readonly IReadOnlyDictionary<string, string> Payments =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["team"] = "payments" };

    [Fact]
    public void With_no_scope_open_the_context_is_read()
    {
        var (userId, labels) = RunAttributionReader.Read(new FixedContext("svc", Payments));

        userId.ShouldBe("svc");
        labels.ShouldNotBeNull()["team"].ShouldBe("payments");
    }

    [Fact]
    public void An_open_scope_wins_over_the_context()
    {
        using var scope = AmbientRunAttributionScope.Begin("ada", null);

        var (userId, labels) = RunAttributionReader.Read(new FixedContext("svc", Payments));

        userId.ShouldBe("ada");
        labels.ShouldBeNull("the scope wins whole: its labels are none, and the context's are not mixed in");
    }

    [Fact]
    public void A_scope_opened_with_no_user_reads_as_no_user_not_as_the_context()
    {
        using var scope = AmbientRunAttributionScope.Begin(null, null);

        var (userId, labels) = RunAttributionReader.Read(new FixedContext("svc", Payments));

        userId.ShouldBeNull();
        labels.ShouldBeNull();
    }

    [Fact]
    public void An_open_scope_is_read_when_no_context_is_registered()
    {
        using var scope = AmbientRunAttributionScope.Begin("ada", Payments);

        var (userId, labels) = RunAttributionReader.Read(context: null);

        userId.ShouldBe("ada");
        labels.ShouldNotBeNull()["team"].ShouldBe("payments");
    }

    [Fact]
    public void A_context_that_throws_is_never_read_while_a_scope_is_open()
    {
        var faults = 0;

        using (AmbientRunAttributionScope.Begin("ada", null))
        {
            RunAttributionReader.Read(new ThrowingContext(), (_, _) => faults++).UserId.ShouldBe("ada");
        }

        faults.ShouldBe(0);
        RunAttributionReader.Read(new ThrowingContext(), (_, _) => faults++).UserId.ShouldBeNull();
        faults.ShouldBe(1);
    }

    private sealed class FixedContext(string? userId, IReadOnlyDictionary<string, string>? labels) : IRunAttributionContext
    {
        public string? UserId => userId;

        public IReadOnlyDictionary<string, string>? Labels => labels;
    }

    private sealed class ThrowingContext : IRunAttributionContext
    {
        public string? UserId => throw new InvalidOperationException("the identity pipeline is down");

        public IReadOnlyDictionary<string, string>? Labels => null;
    }
}
