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

    // Keyed by UID; only the leader populates it. A replica that is not (or no longer) leading
    // forgets everything, so standbys and former leaders report zero instead of stale phases.
    private readonly ConcurrentDictionary<string, string> _phaseByUid = new();

    public OperatorMetrics(IServiceProvider services)
    {
        Metrics.DefaultRegistry.AddBeforeCollectCallback(() =>
        {
            if (services.GetService<LeaderElector>() is { } elector && !elector.IsLeader())
            {
                _phaseByUid.Clear();
            }

            var counts = _phaseByUid.Values.GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
            foreach (var phase in AllPhases)
            {
                _phases.WithLabels(phase).Set(counts.GetValueOrDefault(phase));
            }
        });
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
}
