using k8s;
using k8s.LeaderElection;
using KubeOps.KubernetesClient;
using SingletonOperator.Core;
using SingletonOperator.Core.Reconciliation;

namespace SingletonOperator.Hosting;

/// <summary>Timestamp of the most recent reconcile, set by the controller.</summary>
public sealed class ReconcileHeartbeat(TimeProvider clock)
{
    private long _lastBeatTicks = clock.GetUtcNow().UtcTicks;

    public DateTimeOffset LastBeat => new(Interlocked.Read(ref _lastBeatTicks), TimeSpan.Zero);

    public void Beat() => Interlocked.Exchange(ref _lastBeatTicks, clock.GetUtcNow().UtcTicks);
}

/// <summary>
/// Liveness for the reconcile loop. Every Singleton is requeued at least every
/// <see cref="SingletonReconciler.RequeueSteady"/>, so a leader that has held the Lease for a while,
/// has Singletons to manage and has not reconciled anything for <see cref="StallAfter"/> is stuck
/// (for example a dead queue consumer). /healthz then fails and the kubelet restarts the pod, which
/// hands leadership to the standby.
/// </summary>
public sealed partial class ReconcileLivenessMonitor(
    ReconcileHeartbeat heartbeat,
    IKubernetesClient client,
    IServiceProvider services,
    TimeProvider clock,
    ILogger<ReconcileLivenessMonitor> logger) : BackgroundService
{
    public static readonly TimeSpan StallAfter = SingletonReconciler.RequeueSteady * 3;
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    private volatile bool _healthy = true;
    private DateTimeOffset? _leaderSince;

    public bool IsHealthy => _healthy;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckEvery, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await CheckAsync(stoppingToken);
        }
    }

    /// <summary>
    /// One liveness check, run every <see cref="CheckEvery"/>. Separate from the timer loop so the
    /// unit tests can drive the checks one by one with a fake clock.
    /// </summary>
    internal async Task CheckAsync(CancellationToken stoppingToken)
    {
        var now = clock.GetUtcNow();
        var leading = services.GetService<LeaderElector>()?.IsLeader() ?? true;
        _leaderSince = leading ? _leaderSince ?? now : null;

        if (!leading || now - _leaderSince < StallAfter || now - heartbeat.LastBeat < StallAfter)
        {
            _healthy = true;
            return;
        }

        try
        {
            // Only live Singletons count: one being deleted (e.g. foreground deletion blocked by a
            // pod on a lost node) goes down KubeOps' finalizer path, not ReconcileAsync.
            var hasSingletons = false;
            string? next = null;
            do
            {
                var page = await client.ApiClient.CustomObjects.ListClusterCustomObjectAsync(
                    SingletonConstants.Group, SingletonConstants.Version, SingletonConstants.Plural,
                    continueParameter: next, limit: 200, cancellationToken: stoppingToken);
                if (page is not System.Text.Json.JsonElement json)
                {
                    break;
                }

                hasSingletons = json.TryGetProperty("items", out var items)
                    && items.EnumerateArray().Any(i => !(i.TryGetProperty("metadata", out var m) && m.TryGetProperty("deletionTimestamp", out _)));
                next = json.TryGetProperty("metadata", out var listMeta) && listMeta.TryGetProperty("continue", out var c) ? c.GetString() : null;
            }
            while (!hasSingletons && !string.IsNullOrEmpty(next));

            _healthy = !hasSingletons;
            if (!_healthy)
            {
                LogStalled(heartbeat.LastBeat);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Cannot tell; do not restart the operator because the API server is unreachable.
            _healthy = true;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "No reconcile since {LastBeat} although Singletons exist; reporting unhealthy")]
    private partial void LogStalled(DateTimeOffset lastBeat);
}
