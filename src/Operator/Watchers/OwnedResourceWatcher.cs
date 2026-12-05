using k8s;
using k8s.Autorest;
using k8s.LeaderElection;
using k8s.Models;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Queue;
using KubeOps.KubernetesClient;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;

namespace SingletonOperator.Watchers;

/// <summary>
/// Rule 8: KubeOps watches Singletons only. This watches the Pods and claims the operator
/// labelled with <see cref="SingletonConstants.SingletonLabel"/> and requeues their Singleton,
/// so a deleted or failed pod is noticed immediately rather than at the next resync.
/// </summary>
public sealed partial class OwnedResourceWatcher<TResource>(
    IKubernetesClient client,
    EntityQueue<V1Singleton> queue,
    IServiceProvider services,
    ILogger<OwnedResourceWatcher<TResource>> logger) : BackgroundService
    where TResource : IKubernetesObject<V1ObjectMeta>
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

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
                    if (type is WatchEventType.Error)
                    {
                        // Typically 410 Gone (resourceVersion expired). Its payload is a Status,
                        // not a resource: drop the resume point and reconnect with a full replay.
                        resourceVersion = null;
                        break;
                    }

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
            catch (HttpOperationException e) when (e.Response.StatusCode == System.Net.HttpStatusCode.Gone)
            {
                // 410: the resourceVersion is too old. Start over with a full replay.
                resourceVersion = null;
            }
            catch (Exception e)
            {
                LogWatchFailed(e, kind);
                resourceVersion = null;
            }

            await Task.Delay(RetryDelay, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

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

        await queue(singleton, ReconciliationType.Modified, ReconciliationTriggerSource.Operator, TimeSpan.Zero, 0, ct);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not requeue the owner of a {Kind}")]
    private partial void LogEnqueueFailed(Exception e, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Watch on {Kind} failed; reconnecting")]
    private partial void LogWatchFailed(Exception e, string kind);
}
