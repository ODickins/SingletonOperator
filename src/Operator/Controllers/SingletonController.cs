using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using KubeOps.Abstractions.Events;
using KubeOps.Abstractions.Rbac;
using KubeOps.Abstractions.Reconciliation;
using KubeOps.Abstractions.Reconciliation.Controller;
using KubeOps.KubernetesClient;
using SingletonOperator.Core;
using SingletonOperator.Core.Entities;
using SingletonOperator.Core.Reconciliation;
using SingletonOperator.Hosting;

namespace SingletonOperator.Controllers;

/// <summary>
/// Observe, decide, execute, requeue. All decisions live in <see cref="SingletonReconciler"/>;
/// this class only talks to the API server.
/// </summary>
// RBAC: the chart's ClusterRole rules are generated from these attributes (build/generate-crds.ps1).
[EntityRbac(typeof(V1Singleton), Verbs = RbacVerb.Get | RbacVerb.List | RbacVerb.Watch)]
// Owner references with blockOwnerDeletion need update on the owner's finalizers subresource on
// clusters that enforce it (OwnerReferencesPermissionEnforcement, e.g. OpenShift).
[GenericRbac(Groups = [SingletonConstants.Group], Resources = ["singletons/finalizers"], Verbs = RbacVerb.Update)]
[GenericRbac(Groups = [""], Resources = ["pods"], Verbs = RbacVerb.Get | RbacVerb.List | RbacVerb.Watch | RbacVerb.Create | RbacVerb.Delete)]
[GenericRbac(Groups = [""], Resources = ["persistentvolumeclaims"], Verbs = RbacVerb.Get | RbacVerb.List | RbacVerb.Watch | RbacVerb.Create | RbacVerb.Patch)]
[GenericRbac(Groups = [""], Resources = ["events"], Verbs = RbacVerb.Get | RbacVerb.List | RbacVerb.Create | RbacVerb.Update | RbacVerb.Patch)]
// Read-only: is the pod's node still reporting? (node-loss recovery and status)
[GenericRbac(Groups = [""], Resources = ["nodes"], Verbs = RbacVerb.Get)]
public sealed partial class SingletonController(
    IKubernetesClient client,
    IEventPublisherFactory eventPublisherFactory,
    TimeProvider clock,
    ReconcileHeartbeat heartbeat,
    OperatorMetrics metrics,
    NodeLossRecoveryPolicy recoveryDefaults,
    ILogger<SingletonController> logger) : IEntityController<V1Singleton>
{
    /// <summary>
    /// The generation each Singleton last got the StorageFieldRemoved warning for, so it is published
    /// once per spec version and operator process rather than on every reconcile. Keyed by UID.
    /// </summary>
    private static readonly ConcurrentDictionary<string, long> StorageWarned = new(StringComparer.Ordinal);

    private readonly EventPublisher _publish = eventPublisherFactory.Create();

    public async Task<ReconciliationResult<V1Singleton>> ReconcileAsync(V1Singleton singleton, CancellationToken cancellationToken)
    {
        heartbeat.Beat();
        try
        {
            return await ReconcileCoreAsync(singleton, cancellationToken);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (!(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // KubeOps drops an entity after 5 failed attempts and only picks it up again on the
            // next watch event, which may never come for a Singleton without a pod. A Singleton is
            // never abandoned: every failure is logged, surfaced in status where possible, and
            // retried with a delay.
            var (name, ns) = (singleton.Name(), singleton.Namespace());
            LogReconcileFailed(e, name, ns);
            metrics.Reconciled("Unknown", "Error");
            if (e is not (HttpOperationException or HttpRequestException or TimeoutException or OperationCanceledException))
            {
                // Not an API hiccup: most likely a spec the operator cannot act on. Tell the user.
                await TryRecordFailureAsync(singleton, $"Reconcile failed: {e.GetType().Name}: {e.Message}", cancellationToken);
            }

            return ReconciliationResult<V1Singleton>.Success(singleton, SingletonReconciler.RequeueBlocked);
        }
    }

    private async Task TryRecordFailureAsync(V1Singleton singleton, string message, CancellationToken ct)
    {
        try
        {
            await PublishAsync(singleton, "ReconcileFailed", message, EventType.Warning, ct);
            var now = clock.GetUtcNow().UtcDateTime;
            await WriteStatusAsync(singleton, s => StatusCalculator.Rejected(s, message, now), ct);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            var (name, ns) = (singleton.Name(), singleton.Namespace());
            LogReconcileFailed(e, name, ns);
        }
    }

    private async Task<ReconciliationResult<V1Singleton>> ReconcileCoreAsync(V1Singleton stored, CancellationToken cancellationToken)
    {
        // A Singleton still using the removed spec.storage is reconciled as its translation.
        var singleton = LegacyStorage.Effective(stored);
        if (LegacyStorage.IsUsed(stored) && FirstStorageWarning(stored.Uid(), stored.Generation() ?? 0))
        {
            await PublishAsync(singleton, "StorageFieldRemoved",
                "spec.storage has been removed: move it to volumeClaims, volumeMounts and persistentVolumeClaimRetentionPolicy (see docs/declaring-a-singleton.md#migrating-from-specstorage).",
                EventType.Warning, cancellationToken);
        }

        var name = singleton.Name();
        var ns = singleton.Namespace();

        // Observe.
        var pod = await client.GetAsync<V1Pod>(name, ns, cancellationToken);
        var claims = new List<ObservedClaim>();
        foreach (var volume in PodBuilder.Volumes(singleton))
        {
            var claim = await client.GetAsync<V1PersistentVolumeClaim>(PvcBuilder.ClaimName(name, volume), ns, cancellationToken);
            claims.Add(SingletonReconciler.ObservePvc(singleton, volume, claim));
        }

        var podState = SingletonReconciler.ObservePod(singleton, pod);
        var unreferenced = await ObserveUnreferencedClaimsAsync(singleton, cancellationToken);
        var podsInNamespace = await ObservePodsAsync(singleton, podState, cancellationToken);
        var nodeState = await ObserveNodeAsync(pod, cancellationToken);

        // Decide.
        var action = SingletonReconciler.Decide(singleton, podState, claims, unreferenced, podsInNamespace, nodeState, recoveryDefaults, clock.GetUtcNow().UtcDateTime);
        var actionName = action.Value?.GetType().Name ?? "none";
        LogDecision(name, ns, actionName);

        // Execute.
        var outcome = await ExecuteAsync(singleton, action, cancellationToken);

        metrics.Reconciled(actionName, outcome.Value!.GetType().Name);
        if (outcome.Value is Applied && action.Value is CreatePod { IsRestart: true })
        {
            metrics.PodRestarted();
        }

        // Record and requeue.
        var requeue = outcome switch
        {
            Applied => await RecordAsync(singleton, podState, claims, podsInNamespace, action, cancellationToken),
            AlreadyChanged => SingletonReconciler.RequeueFast,
            Rejected r => await RecordRejectionAsync(singleton, r, podGone: action.Value is CreatePod, cancellationToken),
        };

        return ReconciliationResult<V1Singleton>.Success(stored, requeue);
    }

    /// <summary>True the first time this process sees <paramref name="generation"/> of the Singleton.</summary>
    private static bool FirstStorageWarning(string uid, long generation)
    {
        while (true)
        {
            if (!StorageWarned.TryGetValue(uid, out var seen))
            {
                if (StorageWarned.TryAdd(uid, generation))
                {
                    return true;
                }
            }
            else if (seen == generation)
            {
                return false;
            }
            else if (StorageWarned.TryUpdate(uid, generation, seen))
            {
                return true;
            }
        }
    }

    /// <summary>
    /// The pods in the namespace, read only when a pod is about to be created for a Singleton with
    /// claims: no pod is created while another one still mounts a claim. Best-effort, like the node
    /// read: admission (where enabled) already stops a claim moving between Singletons.
    /// </summary>
    private async Task<IReadOnlyList<V1Pod>> ObservePodsAsync(V1Singleton singleton, PodState pod, CancellationToken ct)
    {
        // Suspended: no pod is created, so who uses the claims does not matter.
        if (pod.Value is not NoPod || PodBuilder.Volumes(singleton).Count == 0 || SingletonReconciler.IsSuspended(singleton))
        {
            return [];
        }

        try
        {
            return [.. await client.ListAsync<V1Pod>(singleton.Namespace(), cancellationToken: ct)];
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            LogPodListFailed(e, singleton.Name(), singleton.Namespace());
            return [];
        }
    }

    /// <summary>
    /// The pod's node, looked up only when it matters: a ready pod proves its node is reporting
    /// (the node controller marks pods not ready when a node is lost), so the common case costs no
    /// extra request.
    /// </summary>
    private async Task<NodeState> ObserveNodeAsync(V1Pod? pod, CancellationToken ct)
    {
        var nodeName = pod?.Spec?.NodeName;
        if (pod is null || string.IsNullOrEmpty(nodeName))
        {
            return new NodeNotChecked();
        }

        var ready = pod.Status?.Conditions?.Any(c => c.Type == "Ready" && c.Status == "True") == true;
        var terminal = pod.Status?.Phase is "Failed" or "Succeeded";
        if (terminal || (ready && pod.Metadata.DeletionTimestamp is null))
        {
            return new NodeNotChecked();
        }

        try
        {
            var node = await client.GetAsync<V1Node>(nodeName, cancellationToken: ct);
            return SingletonReconciler.ObserveNode(nodeName, node);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            // The node is only extra information: never let a failed read (e.g. a custom role
            // without nodes/get) stop the rest of the reconcile.
            LogNodeReadFailed(e, nodeName);
            return new NodeNotChecked();
        }
    }

    public Task<ReconciliationResult<V1Singleton>> DeletedAsync(V1Singleton singleton, CancellationToken cancellationToken)
    {
        // Rule 10: owner references hand the pod (and a non-retained claim) to the garbage collector.
        heartbeat.Beat();
        metrics.Phase(singleton.Uid(), null);
        var (name, ns) = (singleton.Name(), singleton.Namespace());
        LogDeleted(name, ns);
        return Task.FromResult(ReconciliationResult<V1Singleton>.Success(singleton));
    }

    private async Task<ExecutionOutcome> ExecuteAsync(V1Singleton singleton, ReconcileAction action, CancellationToken ct)
    {
        try
        {
            switch (action)
            {
                case CreatePvc c:
                    await client.CreateAsync(c.Claim, ct);
                    await PublishAsync(singleton, "ClaimCreated", $"Created PersistentVolumeClaim {c.Claim.Name()}", EventType.Normal, ct);
                    return new Applied();

                case SetPvcOwnership o:
                    await SetOwnershipAsync(singleton, o, ct);
                    await PublishAsync(singleton, o.Owned ? "ClaimOwned" : "ClaimReleased",
                        o.Owned
                            ? $"PersistentVolumeClaim {o.Claim.Name()} will be deleted with the Singleton (whenDeleted: Delete)"
                            : $"PersistentVolumeClaim {o.Claim.Name()} will be kept when the Singleton is deleted (whenDeleted: Retain)",
                        EventType.Normal, ct);
                    return new Applied();

                case CreatePod c:
                    await client.CreateAsync(c.Pod, ct);
                    await PublishAsync(singleton, c.IsRestart ? "PodRestarted" : "PodCreated",
                        c.IsRestart ? $"Created replacement pod {c.Pod.Name()}" : $"Created pod {c.Pod.Name()}", EventType.Normal, ct);
                    return new Applied();

                case DeletePod d:
                    await DeletePodAsync(d.Pod, ct);
                    await PublishAsync(singleton, "PodDeleted", d.Reason switch
                    {
                        DeleteReason.SpecChanged => $"Deleted pod {d.Pod.Name()} because the spec changed; it will be recreated once gone",
                        DeleteReason.Suspended => $"Deleted pod {d.Pod.Name()} because the Singleton is suspended (spec.suspend: true); no pod is created until it is resumed",
                        _ => $"Deleted pod {d.Pod.Name()} in phase {d.Pod.Status?.Phase}; it will be recreated once gone",
                    }, EventType.Normal, ct);
                    return new Applied();

                case ForceDeletePod f:
                    await ForceDeletePodAsync(f.Pod, ct);
                    var after = SingletonReconciler.IsSuspended(singleton)
                        ? "is not recreated while the Singleton is suspended"
                        : "is recreated on another node";
                    await PublishAsync(singleton, "NodeLost",
                        SingletonReconciler.EvictedByTaintManager(f.Pod)
                            ? $"Node {f.NodeName} not responding since {f.LostSince.ToString("u", CultureInfo.InvariantCulture)}; pod {f.Pod.Name()} was evicted and its deletion deadline {f.Pod.Metadata.DeletionTimestamp?.ToString("u", CultureInfo.InvariantCulture)} plus the timeout has passed, so it was force-deleted (nodeLossRecovery) and {after}"
                            : $"Node {f.NodeName} not responding since {f.LostSince.ToString("u", CultureInfo.InvariantCulture)}; pod {f.Pod.Name()} was deleted before the node was lost, and its deletion deadline {f.Pod.Metadata.DeletionTimestamp?.ToString("u", CultureInfo.InvariantCulture)} and its unreachable toleration after the loss, each plus the timeout, have passed, so it was force-deleted (nodeLossRecovery) and {after}",
                        EventType.Warning, ct);
                    return new Applied();

                case Wait:
                case UpdateStatus:
                    return new Applied();
            }
        }
        catch (HttpOperationException e) when (e.Response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            // Rule 7: 409 on create means it already exists; 404/409 on delete or patch means the
            // object changed under us (gone, or a different UID). Either way: observe again.
            var (name, ns, step) = (singleton.Name(), singleton.Namespace(), action.Value?.GetType().Name ?? "none");
            LogRaced(name, ns, step, (int)e.Response.StatusCode);
            return new AlreadyChanged();
        }
        catch (HttpOperationException e) when (e.Response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
        {
            return new Rejected((int)e.Response.StatusCode, ApiMessage(e));
        }

        throw new UnreachableException();
    }

    private async Task DeletePodAsync(V1Pod pod, CancellationToken ct)
    {
        // Precondition on UID: never delete a pod other than the one we decided about.
        // No gracePeriodSeconds override: never force-delete here (rule 3; see ForceDeletePodAsync).
        await client.ApiClient.CoreV1.DeleteNamespacedPodAsync(
            pod.Name(),
            pod.Namespace(),
            new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = pod.Uid() } },
            cancellationToken: ct);
    }

    private async Task ForceDeletePodAsync(V1Pod pod, CancellationToken ct)
    {
        // Only reached when the Singleton opted into node-loss recovery, the node is lost, the pod was
        // evicted (or deleted before the loss), and its deadline plus the timeout has passed. Grace period 0 removes the
        // object without waiting for the (unreachable) kubelet; the UID precondition still
        // guarantees only this exact pod is removed.
        await client.ApiClient.CoreV1.DeleteNamespacedPodAsync(
            pod.Name(),
            pod.Namespace(),
            new V1DeleteOptions { GracePeriodSeconds = 0, Preconditions = new V1Preconditions { Uid = pod.Uid() } },
            cancellationToken: ct);
    }

    /// <summary>
    /// Claims labelled for this Singleton that no current volumeClaims entry refers to. Only needed to
    /// release them under Retain; best-effort, like the node read.
    /// </summary>
    private async Task<IReadOnlyList<V1PersistentVolumeClaim>> ObserveUnreferencedClaimsAsync(V1Singleton singleton, CancellationToken ct)
    {
        if (!PvcBuilder.RetainOnDelete(singleton) || singleton.Metadata.DeletionTimestamp is not null)
        {
            return [];
        }

        var name = singleton.Name();
        try
        {
            var referenced = PodBuilder.Volumes(singleton).Select(v => PvcBuilder.ClaimName(name, v)).ToHashSet(StringComparer.Ordinal);
            var labelled = await client.ListAsync<V1PersistentVolumeClaim>(singleton.Namespace(), $"{SingletonConstants.SingletonLabel}={name}", cancellationToken: ct);
            return [.. labelled.Where(c => !referenced.Contains(c.Name()))];
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            LogClaimListFailed(e, name, singleton.Namespace());
            return [];
        }
    }

    private async Task SetOwnershipAsync(V1Singleton singleton, SetPvcOwnership o, CancellationToken ct)
    {
        // Also drops a reference to another Singleton left on a claim handed over from it.
        var refs = (o.Claim.Metadata.OwnerReferences ?? [])
            .Where(r => r.Uid != singleton.Uid() && !OwnerReferences.IsOtherSingleton(r, singleton))
            .ToList();
        if (o.Owned)
        {
            refs.Add(OwnerReferences.Owner(singleton));
        }

        // Merge patch carrying resourceVersion: optimistic concurrency, 409 if the claim changed
        // since we observed it (handled as AlreadyChanged). A merge patch replaces the whole list.
        var patch = new V1Patch(
            new V1PersistentVolumeClaim
            {
                Metadata = new V1ObjectMeta { ResourceVersion = o.Claim.ResourceVersion(), OwnerReferences = refs },
            },
            V1Patch.PatchType.MergePatch);
        await client.ApiClient.CoreV1.PatchNamespacedPersistentVolumeClaimAsync(patch, o.Claim.Name(), o.Claim.Namespace(), cancellationToken: ct);
    }

    private async Task<TimeSpan> RecordAsync(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1Pod> podsInNamespace, ReconcileAction action, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var written = await WriteStatusAsync(singleton, s => StatusCalculator.Compute(LegacyStorage.Effective(s), pod, claims, podsInNamespace, action, now), ct);
        if (action.Value is DeletePod { Reason: DeleteReason.Terminated } && written is { BackoffUntil: { } until })
        {
            // Once per back-off step, when it starts; waiting reconciles stay quiet.
            await PublishAsync(singleton, "BackOff",
                $"Pod {singleton.Name()} failed {written.ConsecutiveFailures} times in a row; the replacement is created after {until:u}",
                EventType.Warning, ct);
        }

        return action switch
        {
            Wait w => w.RequeueAfter,
            CreatePvc => SingletonReconciler.RequeueFast,
            SetPvcOwnership => SingletonReconciler.RequeueFast,
            CreatePod => SingletonReconciler.RequeueFast,
            DeletePod => SingletonReconciler.RequeueFast,
            ForceDeletePod => SingletonReconciler.RequeueFast,
            UpdateStatus => SingletonReconciler.RequeueSteady,
        };
    }

    /// <param name="podGone">The refused action was a pod create, so no pod exists (its node and IP are cleared).</param>
    private async Task<TimeSpan> RecordRejectionAsync(V1Singleton singleton, Rejected rejected, bool podGone, CancellationToken ct)
    {
        var (name, ns) = (singleton.Name(), singleton.Namespace());
        LogRejected(name, ns, rejected.StatusCode, rejected.Message);
        await PublishAsync(singleton, "Rejected", rejected.Message, EventType.Warning, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        await WriteStatusAsync(singleton, s => StatusCalculator.Rejected(s, rejected.Message, now, podGone), ct);
        return SingletonReconciler.RequeueBlocked;
    }

    /// <summary>
    /// Writes status computed from the Singleton. On a 409 (our copy is stale, e.g. the spec was
    /// edited meanwhile) the Singleton is re-read and the status recomputed from the fresh copy, so
    /// increments such as restartCount are never lost and never applied twice.
    /// </summary>
    /// <returns>The status now stored, or null when it could not be written.</returns>
    private async Task<V1SingletonStatus?> WriteStatusAsync(V1Singleton singleton, Func<V1Singleton, V1SingletonStatus> compute, CancellationToken ct)
    {
        const int attempts = 3;
        var current = singleton;
        for (var attempt = 1; ; attempt++)
        {
            var status = compute(current);
            metrics.Phase(singleton.Uid(), status.Phase);
            if (current.Status is { } existing && StatusCalculator.Equivalent(existing, status))
            {
                return existing;
            }

            current.Status = status;
            try
            {
                await client.UpdateStatusAsync(current, ct);
                return status;
            }
            catch (HttpOperationException e) when (e.Response.StatusCode is HttpStatusCode.Conflict && attempt < attempts)
            {
                var fresh = await client.GetAsync<V1Singleton>(current.Name(), current.Namespace(), ct);
                if (fresh is null || fresh.Uid() != singleton.Uid())
                {
                    return null;
                }

                current = fresh;
            }
            catch (HttpOperationException e) when (e.Response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            {
                // Gone, or still conflicting after retries: the next reconcile recomputes status.
                var (name, ns) = (singleton.Name(), singleton.Namespace());
                LogRaced(name, ns, "UpdateStatus", (int)e.Response.StatusCode);
                return null;
            }
        }
    }

    private async Task PublishAsync(V1Singleton singleton, string reason, string message, EventType type, CancellationToken ct)
    {
        try
        {
            await _publish(singleton, reason, message, type, ct);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            // Events are best effort; never fail a reconcile because of one (that would also skip
            // the status write that records a restart).
            LogEventFailed(e, reason);
        }
    }

    private static string ApiMessage(HttpOperationException e)
    {
        try
        {
            return KubernetesJson.Deserialize<V1Status>(e.Response.Content)?.Message ?? e.Message;
        }
        catch (System.Text.Json.JsonException)
        {
            return e.Message;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Singleton {Namespace}/{Name}: decided {Action}")]
    private partial void LogDecision(string name, string @namespace, string action);

    [LoggerMessage(Level = LogLevel.Information, Message = "Singleton {Namespace}/{Name} deleted; owned objects are left to garbage collection")]
    private partial void LogDeleted(string name, string @namespace);

    [LoggerMessage(Level = LogLevel.Information, Message = "Singleton {Namespace}/{Name}: {Action} raced with another change (HTTP {Status}); requeueing")]
    private partial void LogRaced(string name, string @namespace, string action, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Singleton {Namespace}/{Name}: API server rejected the request (HTTP {Status}): {Message}")]
    private partial void LogRejected(string name, string @namespace, int status, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Singleton {Namespace}/{Name}: reconcile failed; retrying later")]
    private partial void LogReconcileFailed(Exception e, string name, string @namespace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read node {Node}; node-loss handling skipped for this reconcile")]
    private partial void LogNodeReadFailed(Exception e, string node);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to list the claims of Singleton {Name} in {Namespace}; unreferenced claims are not released this time")]
    private partial void LogClaimListFailed(Exception e, string name, string @namespace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to list the pods in {Namespace} for Singleton {Name}; claims are not checked for other users this time")]
    private partial void LogPodListFailed(Exception e, string name, string @namespace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to publish event {Reason}")]
    private partial void LogEventFailed(Exception e, string reason);
}

/// <summary>The action was carried out.</summary>
internal sealed record Applied;

/// <summary>The world changed between observe and execute (409/404). Observe again.</summary>
internal sealed record AlreadyChanged;

/// <summary>The API server refused the request for a reason retrying will not fix by itself.</summary>
internal sealed record Rejected(int StatusCode, string Message);

internal union ExecutionOutcome(Applied, AlreadyChanged, Rejected);
