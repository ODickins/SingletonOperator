using FluentAssertions;
using SingletonOperator.Core;
using SingletonOperator.Hosting;

namespace SingletonOperator.Tests;

/// <summary>
/// singleton_phase is reported by the leader only: a standby (or a former leader) reports zero
/// instead of stale phases. Checked on the counts the collect callback publishes, since the
/// prometheus-net registry itself is shared by the whole test process.
/// </summary>
/// <remarks>
/// Each OperatorMetrics adds a collect callback to the process-wide Metrics.DefaultRegistry that is never
/// removed, and its counters are process-wide too. Do not assert on registry or counter values here: tests
/// run in parallel and would see each other's instances.
/// </remarks>
public sealed class OperatorMetricsTests
{
    [Fact]
    public void The_leader_reports_its_Singletons_by_phase()
    {
        var metrics = new OperatorMetrics(Leadership.NoElection());
        metrics.Phase("a", SingletonConstants.Phases.Failed);
        metrics.Phase("b", SingletonConstants.Phases.Failed);
        metrics.Phase("c", SingletonConstants.Phases.Running);
        metrics.Phase("c", SingletonConstants.Phases.Running);

        metrics.PhaseCounts().Should().BeEquivalentTo(new Dictionary<string, int>
        {
            [SingletonConstants.Phases.Failed] = 2,
            [SingletonConstants.Phases.Running] = 1,
        });

        metrics.Phase("a", null);
        metrics.PhaseCounts()[SingletonConstants.Phases.Failed].Should().Be(1);
    }

    [Fact]
    public async Task An_elected_leader_reports()
    {
        using var election = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var metrics = new OperatorMetrics(await Leadership.LeaderAsync(election.Token));
        metrics.Phase("a", SingletonConstants.Phases.Failed);

        metrics.PhaseCounts().Should().ContainKey(SingletonConstants.Phases.Failed);
        await election.CancelAsync();
    }

    [Fact]
    public async Task A_former_leader_forgets_the_phases_it_saw()
    {
        await using var election = await Leadership.SwitchableLeaderAsync(TestContext.Current.CancellationToken);
        var metrics = new OperatorMetrics(election.Services);
        metrics.Phase("a", SingletonConstants.Phases.Failed);
        metrics.PhaseCounts().Should().ContainKey(SingletonConstants.Phases.Failed);

        await election.LoseAsync();
        metrics.PhaseCounts().Should().BeEmpty();

        // Re-elected, it reports only what it sees from now on, not the phases from before.
        await election.RegainAsync();
        metrics.PhaseCounts().Should().BeEmpty();
    }

    /// <summary>
    /// Leadership lost and won back between two scrapes: meanwhile the other leader handled the
    /// deletion of a Singleton this replica had counted, so its entries must go when it stops leading,
    /// not only at a scrape that happens to fall while it is not leading.
    /// </summary>
    [Fact]
    public async Task A_leader_that_loses_and_regains_leadership_between_scrapes_forgets_what_it_saw()
    {
        await using var election = await Leadership.SwitchableLeaderAsync(TestContext.Current.CancellationToken);
        var metrics = new OperatorMetrics(election.Services);
        metrics.Phase("a", SingletonConstants.Phases.Failed);
        metrics.OwnershipRejected("a", true);

        await election.LoseAsync();
        await election.RegainAsync();

        metrics.PhaseCounts().Should().BeEmpty();
        metrics.OwnershipRejectedCount().Should().Be(0);
    }

    [Fact]
    public void A_standby_reports_nothing_and_forgets_what_it_saw()
    {
        var metrics = new OperatorMetrics(Leadership.Standby());
        metrics.Phase("a", SingletonConstants.Phases.Failed);
        metrics.OwnershipRejected("a", true);

        metrics.PhaseCounts().Should().BeEmpty();
        metrics.OwnershipRejectedCount().Should().Be(0);
    }

    [Fact]
    public void The_leader_counts_Singletons_whose_claim_ownership_was_refused()
    {
        var metrics = new OperatorMetrics(Leadership.NoElection());
        metrics.OwnershipRejected("a", true);
        metrics.OwnershipRejected("a", true);
        metrics.OwnershipRejected("b", true);
        metrics.OwnershipRejected("c", false);
        metrics.OwnershipRejectedCount().Should().Be(2);

        // Cleared once the refusal clears, or when the Singleton is deleted.
        metrics.OwnershipRejected("a", false);
        metrics.OwnershipRejectedCount().Should().Be(1);
    }

    [Fact]
    public async Task A_former_leader_forgets_the_refusals_it_saw()
    {
        await using var election = await Leadership.SwitchableLeaderAsync(TestContext.Current.CancellationToken);
        var metrics = new OperatorMetrics(election.Services);
        metrics.OwnershipRejected("a", true);
        metrics.OwnershipRejectedCount().Should().Be(1);

        await election.LoseAsync();
        metrics.OwnershipRejectedCount().Should().Be(0);

        await election.RegainAsync();
        metrics.OwnershipRejectedCount().Should().Be(0);
    }
}
