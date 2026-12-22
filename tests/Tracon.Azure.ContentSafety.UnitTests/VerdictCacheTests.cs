using Tracon.Azure.ContentSafety.UnitTests.Infrastructure;

namespace Tracon.Azure.ContentSafety.UnitTests;

/// <summary>The cache of allowed verdicts: per tenant, bounded in number and time, safe under concurrent use.</summary>
public sealed class VerdictCacheTests
{
    [Fact]
    public void One_tenants_allow_does_not_serve_another()
    {
        var cache = Cache();
        cache.Allow(VerdictCache.KeyFor("acme", "text", "settings", "same text"));

        cache.Allowed(VerdictCache.KeyFor("acme", "text", "settings", "same text")).ShouldBeTrue();
        cache.Allowed(VerdictCache.KeyFor("globex", "text", "settings", "same text")).ShouldBeFalse();
        cache.Allowed(VerdictCache.KeyFor(null, "text", "settings", "same text")).ShouldBeFalse();
    }

    [Fact]
    public void The_check_the_settings_and_the_content_are_all_part_of_the_key()
    {
        var key = VerdictCache.KeyFor("acme", "text", "settings", "content");

        string[] others =
        [
            key,
            VerdictCache.KeyFor("acme", "prompt-shield/user", "settings", "content"),
            VerdictCache.KeyFor("acme", "text", "other", "content"),
            VerdictCache.KeyFor("acme", "text", "settings", "content "),

            // Length-prefixed parts: moving a character across a boundary changes the key.
            VerdictCache.KeyFor("acmet", "ext", "settings", "content"),

            // A lone surrogate is not replaced on the way into the hash.
            VerdictCache.KeyFor("acme", "text", "settings", "\uD800"),
            VerdictCache.KeyFor("acme", "text", "settings", "\uD801"),
        ];

        others.Distinct(StringComparer.Ordinal).Count().ShouldBe(others.Length);
    }

    [Fact]
    public void An_entry_expires_after_the_duration()
    {
        var clock = new ManualClock();
        var cache = new VerdictCache(10, TimeSpan.FromMinutes(10), clock);
        cache.Allow("a");

        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        cache.Allowed("a").ShouldBeTrue();

        clock.Advance(TimeSpan.FromSeconds(1));
        cache.Allowed("a").ShouldBeFalse();
    }

    [Fact]
    public void The_least_recently_used_entry_leaves_first()
    {
        var cache = Cache(capacity: 2);
        cache.Allow("a");
        cache.Allow("b");
        cache.Allowed("a").ShouldBeTrue();
        cache.Allow("c");

        cache.Allowed("a").ShouldBeTrue();
        cache.Allowed("b").ShouldBeFalse();
        cache.Allowed("c").ShouldBeTrue();
    }

    [Fact]
    public void A_capacity_of_zero_remembers_nothing()
    {
        var cache = Cache(capacity: 0);
        cache.Allow("a");

        cache.Allowed("a").ShouldBeFalse();
    }

    [Fact]
    public async Task Concurrent_use_keeps_the_cache_whole()
    {
        var cache = Cache(capacity: 64);
        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(
            () =>
            {
                for (var index = 0; index < 2_000; index++)
                {
                    var key = $"{worker % 3}-{index % 100}";
                    cache.Allow(key);
                    cache.Allowed(key);
                }
            },
            TestContext.Current.CancellationToken));

        await Task.WhenAll(workers);

        cache.Allow("last");
        cache.Allowed("last").ShouldBeTrue();
    }

    private static VerdictCache Cache(int capacity = 10) => new(capacity, TimeSpan.FromMinutes(10), new ManualClock());
}
