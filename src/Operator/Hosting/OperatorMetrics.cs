using System.Collections.Concurrent;
using k8s.LeaderElection;
using Prometheus;
using SingletonOperator.Core;

namespace SingletonOperator.Hosting;

/// <summary>Prometheus metrics for alerting on Singletons (exported on /metrics).</summary>
public sealed class OperatorMetrics
{
    private static readonly string[] AllPhases =
    [
        SingletonConstants.Phases.Pending,
        SingletonConstants.Phases.Running,
        SingletonConstants.Phases.Restarting,
        SingletonConstants.Phases.Terminating,
        SingletonConstants.Phases.Failed,
        SingletonConstants.Phases.Suspended,
    ];

    private readonly Counter _reconciles = Metrics.CreateCounter(
        "singleton_reconcile_total", "Reconciles by decided action and outcome.", "action", "outcome");

    private readonly Counter _restarts = Metrics.CreateCounter(
        "singleton_pod_restarts_total", "Pods the operator replaced (failed, deleted or spec changed).");

    private readonly Gauge _phases = Metrics.CreateGauge(
        "singleton_phase", "Singletons known to the leader, by status phase.", "phase");

    private readonly Gauge _ownershipRejected = Metrics.CreateGauge(
        "singleton_claim_ownership_rejected",
        "Singletons known to the leader whose ClaimOwnership condition is Rejected: a claim's owner references do not match its storage entry's retainOnDelete because the API server refused the change. For a retained claim, deleting such a Singleton deletes the claim.");

    // Keyed by UID; only the leader populates them. A replica forgets everything when it stops
    // leading, and again at any scrape while it is not leading, so standbys and former leaders report
    // zero instead of stale values. The scrape-time check alone would miss a replica that loses and
    // regains leadership between two scrapes: Singletons deleted meanwhile (DeletedAsync ran on the
    // other leader) would stay counted until the next loss.
    private readonly ConcurrentDictionary<string, string> _phaseByUid = new();
    private readonly ConcurrentDictionary<string, byte> _ownershipRejectedUids = new();

    private readonly IServiceProvider _services;

    public OperatorMetrics(IServiceProvider services)
    {
        _services = services;

        // The elector is a DI singleton (KubeOps), so this handler sees every loss for the life of
        // the process; the metrics are a singleton too, so it is never removed.
        if (services.GetService<LeaderElector>() is { } elector)
        {
            elector.OnStoppedLeading += Forget;
        }
        Metrics.DefaultRegistry.AddBeforeCollectCallback(() =>
        {
            var counts = PhaseCounts();
            foreach (var phase in AllPhases)
            {
                _phases.WithLabels(phase).Set(counts.GetValueOrDefault(phase));
            }

            _ownershipRejected.Set(OwnershipRejectedCount());
        });
    }

    /// <summary>
    /// Singletons per phase as this replica should report them: what it saw while leading, or
    /// nothing at all when it is not leading. Separate from the collect callback so the unit tests
    /// can check it without the process-wide registry.
    /// </summary>
    internal Dictionary<string, int> PhaseCounts()
    {
        ForgetUnlessLeading();
        return _phaseByUid.Values.GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>Singletons whose ClaimOwnership is Rejected, reported like <see cref="PhaseCounts"/>.</summary>
    /// <remarks>
    /// Its own gauge rather than part of the phase: a refused owner-reference change does not make a
    /// working Singleton Failed, but for a retained claim it means deleting the Singleton deletes the claim,
    /// so it needs an alert that the condition and its one-off event cannot give.
    /// </remarks>
    internal int OwnershipRejectedCount()
    {
        ForgetUnlessLeading();
        return _ownershipRejectedUids.Count;
    }

    private void ForgetUnlessLeading()
    {
        if (_services.GetService<LeaderElector>() is { } elector && !elector.IsLeader())
        {
            Forget();
        }
    }

    private void Forget()
    {
        _phaseByUid.Clear();
        _ownershipRejectedUids.Clear();
    }

    public void Reconciled(string action, string outcome) => _reconciles.WithLabels(action, outcome).Inc();

    public void PodRestarted() => _restarts.Inc();

    public void Phase(string uid, string? phase)
    {
        if (phase is null)
        {
            _phaseByUid.TryRemove(uid, out _);
        }
        else
        {
            _phaseByUid[uid] = phase;
        }
    }

    /// <summary>Records whether the Singleton's written ClaimOwnership condition is Rejected; false also forgets a deleted Singleton.</summary>
    public void OwnershipRejected(string uid, bool rejected)
    {
        if (rejected)
        {
            _ownershipRejectedUids[uid] = 0;
        }
        else
        {
            _ownershipRejectedUids.TryRemove(uid, out _);
        }
    }
}
