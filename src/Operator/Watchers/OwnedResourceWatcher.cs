using k8s;
using k8s.Autorest;
using k8s.LeaderElection;
using k8s.Models;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Queue;
using KubeOps.KubernetesClient;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Hosting;

namespace SingletonOperator.Watchers;

/// <summary>
/// Rule 8: KubeOps watches Singletons only. This watches the Pods and claims the operator
/// labelled with <see cref="SingletonConstants.SingletonLabel"/> and requeues their Singleton,
/// so a deleted or failed pod is noticed immediately rather than at the next resync. KubeOps does
/// nothing with a Singleton that is being deleted, so one under foreground deletion is also handed
/// to <see cref="ForegroundDeletionRecovery"/>: the garbage collector deletes its pod right after
/// marking it, and that pod event is the earliest sign of it this operator gets.
/// </summary>
public sealed partial class OwnedResourceWatcher<TResource>(
    IKubernetesClient client,
    EntityQueue<V1Singleton> queue,
    ForegroundDeletionRecovery foregroundDeletions,
    IServiceProvider services,
    TimeProvider clock,
    ILogger<OwnedResourceWatcher<TResource>> logger) : BackgroundService
    where TResource : IKubernetesObject<V1ObjectMeta>
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var elector = services.GetService<LeaderElector>();
        var kind = typeof(TResource).Name;
        string? resourceVersion = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // First connect (no resourceVersion): the server replays every existing object as
                // ADDED, which also re-syncs after an operator restart. Reconnects resume from the
                // last seen resourceVersion, so a routine watch timeout does not replay everything.
                await foreach (var (type, resource) in client.WatchAsync<TResource>(
                                   @namespace: null,
                                   resourceVersion: resourceVersion,
                                   labelSelector: SingletonConstants.SingletonLabel,
                                   allowWatchBookmarks: true,
                                   cancellationToken: stoppingToken))
                {
                    // No Error case: KubernetesClient never yields a watch ERROR event. It throws a
                    // KubernetesException carrying the event's Status instead (handled below).
                    if (resource?.Metadata?.ResourceVersion is { Length: > 0 } rv)
                    {
                        resourceVersion = rv;
                    }

                    if (type is WatchEventType.Bookmark || resource is null)
                    {
                        continue;
                    }

                    // Only the leader reconciles; standbys keep the watch warm but do not queue.
                    if (elector is not null && !elector.IsLeader())
                    {
                        continue;
                    }

                    try
                    {
                        await EnqueueOwnerAsync(resource, stoppingToken);
                    }
                    catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                    {
                        // The periodic resync still covers this Singleton; keep watching.
                        LogEnqueueFailed(e, kind);
                    }
                }
            }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (IsExpired(e))
            {
                // 410: the resourceVersion is too old. This is routine (the server keeps a limited
                // history), so log quietly and start over with a full replay.
                LogWatchExpired(kind);
                resourceVersion = null;
            }
            catch (Exception e)
            {
                LogWatchFailed(e, kind);
                resourceVersion = null;
            }

            // Through the injected clock so the unit tests can run the reconnect loop without waiting.
            await Task.Delay(RetryDelay, clock, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// The resume point has expired. A reconnect with a too-old resourceVersion fails one of two ways:
    /// a 410 HTTP response (HttpOperationException), or a 200 response whose stream carries an ERROR
    /// event with a 410 Status, which KubernetesClient throws as a KubernetesException.
    /// </summary>
    internal static bool IsExpired(Exception e) => e is
        HttpOperationException { Response.StatusCode: System.Net.HttpStatusCode.Gone }
        or KubernetesException { Status.Code: 410 };

    private async Task EnqueueOwnerAsync(TResource resource, CancellationToken ct)
    {
        if (resource.Metadata.Labels?.TryGetValue(SingletonConstants.SingletonLabel, out var owner) != true || string.IsNullOrEmpty(owner))
        {
            return;
        }

        var singleton = await client.GetAsync<V1Singleton>(owner, resource.Namespace(), ct);
        if (singleton is null)
        {
            return;
        }

        // Only wakes the sweep, which reads the Singleton again and acts on the leader only.
        foregroundDeletions.Notify(singleton);
        await queue(singleton, ReconciliationType.Modified, ReconciliationTriggerSource.Operator, TimeSpan.Zero, 0, ct);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not requeue the owner of a {Kind}")]
    private partial void LogEnqueueFailed(Exception e, string kind);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Watch on {Kind} expired; reconnecting with a full replay")]
    private partial void LogWatchExpired(string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Watch on {Kind} failed; reconnecting")]
    private partial void LogWatchFailed(Exception e, string kind);
}
