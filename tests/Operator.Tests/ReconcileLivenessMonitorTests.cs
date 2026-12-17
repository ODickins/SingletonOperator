using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SingletonOperator.Hosting;

namespace SingletonOperator.Tests;

/// <summary>
/// The reconcile-loop liveness check: unhealthy only on a leader that has led for StallAfter, has
/// not reconciled for StallAfter, and has live Singletons. Checks are driven one by one on a
/// test clock.
/// </summary>
public sealed class ReconcileLivenessMonitorTests : IDisposable
{
    private static readonly TimeSpan StallAfter = ReconcileLivenessMonitor.StallAfter;

    private readonly FakeKubernetesClient _client = new();
    private readonly TestClock _clock = new();
    private readonly ReconcileHeartbeat _heartbeat;

    public ReconcileLivenessMonitorTests() => _heartbeat = new ReconcileHeartbeat(_clock);

    public void Dispose() => _client.Dispose();

    private ReconcileLivenessMonitor Monitor(IServiceProvider? services = null) =>
        new(_heartbeat, _client, services ?? Leadership.NoElection(), _clock, NullLogger<ReconcileLivenessMonitor>.Instance);

    private static string Page(string? next, params bool[] deleting)
    {
        var items = string.Join(",", deleting.Select((d, i) => d
            ? "{\"metadata\":{\"name\":\"s" + i + "\",\"deletionTimestamp\":\"2026-12-01T00:00:00Z\"}}"
            : "{\"metadata\":{\"name\":\"s" + i + "\"}}"));
        var meta = next is null ? "{}" : $$"""{"continue":"{{next}}"}""";
        return $$"""{"apiVersion":"singleton.io/v1","kind":"SingletonList","metadata":{{meta}},"items":[{{items}}]}""";
    }

    private void ListReturns(params string[] pages)
    {
        var i = 0;
        _client.Http.Respond = _ => (HttpStatusCode.OK, pages[Math.Min(i++, pages.Length - 1)]);
    }

    private IReadOnlyList<HttpCall> ListCalls => _client.Http.Calls;

    /// <summary>A leader whose first check was at the start and that has not reconciled since.</summary>
    private async Task<ReconcileLivenessMonitor> StalledLeaderAsync(IServiceProvider? services = null)
    {
        var monitor = Monitor(services);
        await monitor.CheckAsync(TestContext.Current.CancellationToken);
        _clock.Advance(StallAfter);
        return monitor;
    }

    [Fact]
    public async Task Stalled_leader_with_live_Singletons_is_unhealthy()
    {
        ListReturns(Page(null, false));
        var monitor = await StalledLeaderAsync();

        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeFalse();
        ListCalls.Should().ContainSingle().Which.PathAndQuery.Should().Contain("/singletons").And.Contain("limit=200");
    }

    [Fact]
    public async Task A_reconcile_makes_it_healthy_again()
    {
        ListReturns(Page(null, false));
        var monitor = await StalledLeaderAsync();
        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        _heartbeat.Beat();
        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task Recent_reconcile_is_healthy_without_asking_the_API_server()
    {
        var monitor = await StalledLeaderAsync();
        _heartbeat.Beat();

        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeTrue();
        ListCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_leader_gets_StallAfter_before_it_can_be_unhealthy()
    {
        ListReturns(Page(null, false));
        // The process has been up (and silent) for a long time before it starts leading.
        _clock.Advance(StallAfter * 4);
        var monitor = Monitor();

        await monitor.CheckAsync(TestContext.Current.CancellationToken);
        _clock.Advance(StallAfter - TimeSpan.FromSeconds(1));
        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeTrue();
        ListCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task No_Singletons_is_healthy()
    {
        ListReturns(Page(null));
        var monitor = await StalledLeaderAsync();

        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task Only_Singletons_being_deleted_is_healthy()
    {
        ListReturns(Page(null, true, true));
        var monitor = await StalledLeaderAsync();

        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeTrue();
    }

    [Fact]
    public async Task Pages_through_the_list_until_a_live_Singleton_is_found()
    {
        ListReturns(Page("token-2", true), Page("token-3", false), Page(null, false));
        var monitor = await StalledLeaderAsync();

        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeFalse();
        ListCalls.Should().HaveCount(2, "it stops at the first page with a live Singleton");
        ListCalls[1].PathAndQuery.Should().Contain("continue=token-2");
    }

    [Fact]
    public async Task An_unreachable_API_server_is_healthy()
    {
        _client.Http.Respond = _ => (HttpStatusCode.ServiceUnavailable, Api.StatusBody(HttpStatusCode.ServiceUnavailable, "down"));
        var monitor = await StalledLeaderAsync();

        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeTrue();
        ListCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task A_standby_is_always_healthy_and_never_lists()
    {
        ListReturns(Page(null, false));
        var monitor = await StalledLeaderAsync(Leadership.Standby());

        await monitor.CheckAsync(TestContext.Current.CancellationToken);
        _clock.Advance(StallAfter * 10);
        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeTrue();
        ListCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_leader_that_lost_the_Lease_gets_StallAfter_again_when_re_elected()
    {
        ListReturns(Page(null, false));
        await using var election = await Leadership.SwitchableLeaderAsync(TestContext.Current.CancellationToken);
        var monitor = Monitor(election.Services);
        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        // Lost the Lease and stood by, silent, for a long time.
        await election.LoseAsync();
        await monitor.CheckAsync(TestContext.Current.CancellationToken);
        _clock.Advance(StallAfter * 4);
        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        // Re-elected: its leadership starts now, not at the first election.
        await election.RegainAsync();
        await monitor.CheckAsync(TestContext.Current.CancellationToken);
        monitor.IsHealthy.Should().BeTrue();
        ListCalls.Should().BeEmpty();

        // The grace still ends: StallAfter later, a silent leader with Singletons is unhealthy.
        _clock.Advance(StallAfter);
        await monitor.CheckAsync(TestContext.Current.CancellationToken);
        monitor.IsHealthy.Should().BeFalse();
    }

    [Fact]
    public async Task An_elected_leader_is_checked()
    {
        ListReturns(Page(null, false));
        using var election = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var monitor = await StalledLeaderAsync(await Leadership.LeaderAsync(election.Token));

        await monitor.CheckAsync(TestContext.Current.CancellationToken);

        monitor.IsHealthy.Should().BeFalse();
        await election.CancelAsync();
    }
}
