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
// KubeOps' event publisher (KubeOpsEventPublisherFactory) writes core/v1 Events only: it reads the
// event by its hashed name (get), then creates it or replaces it with the count bumped (update).
// It never lists, watches or patches events, and never uses events.k8s.io.
[GenericRbac(Groups = [""], Resources = ["events"], Verbs = RbacVerb.Get | RbacVerb.Create | RbacVerb.Update)]
// Read-only: is the pod's node still reporting? (node-loss recovery and status)
[GenericRbac(Groups = [""], Resources = ["nodes"], Verbs = RbacVerb.Get)]
public sealed partial class SingletonController(
    IKubernetesClient client,
    IEventPublisherFactory eventPublisherFactory,
    TimeProvider clock,
    ReconcileHeartbeat heartbeat,
    OperatorMetrics metrics,
    FailureHolds holds,
    NodeLossRecoveryPolicy recoveryDefaults,
    ILogger<SingletonController> logger) : IEntityController<V1Singleton>
{
    private readonly EventPublisher _publish = eventPublisherFactory.Create();

    public Task<ReconciliationResult<V1Singleton>> ReconcileAsync(V1Singleton singleton, CancellationToken cancellationToken)
    {
        heartbeat.Beat();
        return ReconcileGuardedAsync(singleton, cancellationToken);
    }

    /// <summary>
    /// Reconciles a Singleton that is being deleted with foreground propagation, which KubeOps never
    /// hands to <see cref="ReconcileAsync"/> (its finalizer path takes over once a deletionTimestamp
    /// is set). Called by <see cref="ForegroundDeletionRecovery"/>, so node-loss recovery can remove
    /// the pod the garbage collector waits for. Does not beat the reconcile heartbeat: the liveness
    /// check is about the KubeOps queue, which this does not go through.
    /// </summary>
    public Task<ReconciliationResult<V1Singleton>> ReconcileDeletingAsync(V1Singleton singleton, CancellationToken cancellationToken) =>
        ReconcileGuardedAsync(singleton, cancellationToken);

    private async Task<ReconciliationResult<V1Singleton>> ReconcileGuardedAsync(V1Singleton singleton, CancellationToken cancellationToken)
    {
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

    private async Task<ReconciliationResult<V1Singleton>> ReconcileCoreAsync(V1Singleton singleton, CancellationToken cancellationToken)
    {
        var name = singleton.Name();
        var ns = singleton.Namespace();

        // Observe. Without the pod and its claims nothing can be decided, so a refused read stops
        // the reconcile here (before any action) and is reported on the Singleton.
        V1Pod? pod;
        var claims = new List<ObservedClaim>();
        var reading = $"get pods {name}";
        try
        {
            pod = await client.GetAsync<V1Pod>(name, ns, cancellationToken);
            foreach (var volume in PodBuilder.Volumes(singleton))
            {
                var claimName = PvcBuilder.ClaimName(name, volume);
                reading = $"get persistentvolumeclaims {claimName}";
                var claim = await client.GetAsync<V1PersistentVolumeClaim>(claimName, ns, cancellationToken);
                claims.Add(SingletonReconciler.ObservePvc(singleton, volume, claim));
            }
        }
        catch (HttpOperationException e) when (e.Response.StatusCode is HttpStatusCode.Forbidden)
        {
            // A missing permission (a custom or trimmed role) does not go away by retrying, unlike
            // the 5xx, 429, timeouts and network errors the catch-all retries quietly. 401 is left
            // to the catch-all on purpose: it means the operator's own credentials were refused
            // (an expired or rotating token), so the status write would be refused too, and the
            // client picks up a renewed token by itself.
            var message = $"The operator may not {reading} in namespace {ns} (HTTP 403): {ApiMessage(e)}. Grant it the permission; retrying every {(int)SingletonReconciler.RequeueBlocked.TotalSeconds}s. Until then the pod, if any, is left as it is and may still be running; its state is not tracked, and the pod, node and IP shown are the last ones observed.";
            return ReconciliationResult<V1Singleton>.Success(singleton, await RecordReadForbiddenAsync(singleton, message, cancellationToken));
        }

        // One "now" for the pod-list skip and the decision, so they agree on whether a back-off holds.
        var now = clock.GetUtcNow().UtcDateTime;
        var podState = SingletonReconciler.ObservePod(singleton, pod);
        var unreferenced = await ObserveUnreferencedClaimsAsync(singleton, cancellationToken);
        var podsInNamespace = await ObservePodsAsync(singleton, podState, now, cancellationToken);
        var nodeState = await ObserveNodeAsync(singleton, pod, cancellationToken);

        // Decide.
        var action = SingletonReconciler.Decide(singleton, podState, claims, unreferenced, podsInNamespace, nodeState, recoveryDefaults, now);
        var actionName = action.Value?.GetType().Name ?? "none";
        LogDecision(name, ns, actionName);

        // Read before any status write of this reconcile, which replaces singleton.Status.
        var ownershipBefore = OwnershipCondition(singleton.Status);
        var readyBefore = ReadyCondition(singleton.Status);

        // Execute. A refused owner-reference patch only changes what the garbage collector deletes
        // with the Singleton, so it must not freeze the reconcile on a step that keeps failing
        // (a policy or role that forbids it does not go away by retrying): it is recorded, and
        // Decide is asked again without it, so the pod is still managed. Decide alone says when a
        // refusal blocks a new pod. Bounded: each pass adds a claim, and a claim refused twice
        // falls through to RecordRejectionAsync.
        var refusals = new List<OwnershipRefusal>();
        var outcome = await ExecuteRecordedAsync(action);
        while (outcome.Value is Rejected refused && action.Value is SetPvcOwnership o && refusals.TrueForAll(r => r.ClaimName != o.Claim.Name()))
        {
            LogOwnershipRejected(name, ns, o.Claim.Name(), refused.StatusCode, refused.Message);
            metrics.Reconciled(actionName, nameof(Rejected));
            refusals.Add(new OwnershipRefusal(o.Claim.Name(), refused.StatusCode, refused.Message));
            action = SingletonReconciler.Decide(singleton, podState, claims, unreferenced, podsInNamespace, nodeState, recoveryDefaults, now, refusals);
            actionName = action.Value?.GetType().Name ?? "none";
            LogDecision(name, ns, actionName);
            outcome = await ExecuteRecordedAsync(action);
        }

        metrics.Reconciled(actionName, outcome.Value!.GetType().Name);

        // A hold only lives while the decision is to delete the failed pod: once the pod is gone,
        // replaced, or the Singleton suspended, a held entry would only linger (and a later hold of
        // the same pod would start from a stale time). While the decision still is to delete it (a
        // hold that ran out but whose delete failed, or a status write that kept conflicting), the
        // entry stays, so the hold keeps its start time. RecordFailureFirstAsync ends it once the
        // failure is recorded or the write is refused.
        if (action.Value is not DeletePod { Reason: DeleteReason.Terminated })
        {
            holds.Forget(singleton.Uid());
        }

        if (outcome.Value is Applied && action.Value is CreatePod { IsRestart: true })
        {
            metrics.PodRestarted();
        }

        // The status records the pod as the API server created it: its UID is what makes the
        // restart count safe to recompute (see StatusCalculator.Restart).
        if (outcome.Value is Applied { Created: { } created } && action.Value is CreatePod create)
        {
            action = create with { Pod = created };
        }

        // Record and requeue.
        var requeue = outcome switch
        {
            Applied => await RecordAsync(singleton, ownershipBefore, readyBefore, podState, claims, unreferenced, podsInNamespace, refusals, nodeState, action, cancellationToken),
            AlreadyChanged => SingletonReconciler.RequeueFast,
            Held h => h.RequeueAfter,
            Rejected r => await RecordRejectionAsync(singleton, ownershipBefore, r, podGone: action.Value is CreatePod, claims, unreferenced, refusals, cancellationToken),
        };

        return ReconciliationResult<V1Singleton>.Success(singleton, requeue);

        // A failed pod is the evidence for the crash-loop back-off, and it is gone once deleted: the
        // failure is written to status first, so a status write lost after the delete cannot reset
        // the back-off. The status write is idempotent (status.lastFailedPodUID), so a delete that
        // fails and is retried later does not count the failure twice.
        async Task<ExecutionOutcome> ExecuteRecordedAsync(ReconcileAction next)
        {
            if (next.Value is DeletePod { Reason: DeleteReason.Terminated } failed
                && await RecordFailureFirstAsync(singleton, failed.Pod, podState, claims, unreferenced, podsInNamespace, refusals, next, cancellationToken) is { } instead)
            {
                return instead;
            }

            return await ExecuteAsync(singleton, next, cancellationToken);
        }
    }

    /// <summary>
    /// Writes the status that counts the failed pod before it is deleted.
    /// <list type="bullet">
    /// <item>A transient failure (still failing after <see cref="WriteStatusAsync"/>'s retries) keeps
    /// the failed pod, since deleting it would lose the failure, but only while the back-off this
    /// failure earns has not run out, counted from when the pod ended (<see cref="FailureHold"/>).
    /// Keeping a dead pod is itself a back-off; once it has lasted as long as the one it stands in
    /// for, keeping it longer protects nothing and only keeps the Singleton down, so the pod is
    /// deleted anyway and only the back-off is lost. The hold is published as a Warning event,
    /// once per pod, because the status that would show it cannot be written.</item>
    /// <item>A refusal (403, 422, ...) does not go away by retrying, so the pod is deleted at once and
    /// only the back-off is lost.</item>
    /// </list>
    /// </summary>
    /// <param name="failed">The failed pod the action deletes.</param>
    /// <returns>
    /// Null to go on with the delete; <see cref="AlreadyChanged"/> when the Singleton is gone or
    /// recreated, or its status write kept conflicting (observe again); <see cref="Held"/> while
    /// the pod is kept.
    /// </returns>
    private async Task<ExecutionOutcome?> RecordFailureFirstAsync(V1Singleton singleton, V1Pod failed, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim>? unreferenced, PodsObservation podsInNamespace, IReadOnlyList<OwnershipRefusal> refusals, ReconcileAction action, CancellationToken ct)
    {
        var (name, ns) = (singleton.Name(), singleton.Namespace());
        var now = clock.GetUtcNow().UtcDateTime;
        V1SingletonStatus Compute(V1Singleton s) => StatusCalculator.Compute(s, pod, claims, podsInNamespace, unreferenced, refusals, action, now);
        try
        {
            var written = await WriteStatusAsync(singleton, Compute, ct);
            if (written is null)
            {
                // Not written (still conflicting, or the Singleton is gone): the pod is still there,
                // so a hold keeps its start time. Ending it here would let the next transient failure
                // start a fresh full hold under a node clock that runs ahead.
                return new AlreadyChanged();
            }

            // Counted (status.lastFailedPodUID), so any later hold of this pod is zero anyway.
            holds.End(singleton.Uid(), failed.Uid());
            return null;
        }
        catch (HttpOperationException e) when (!IsTransient(e, ct))
        {
            var error = $"HTTP {(int)e.Response.StatusCode}";
            holds.End(singleton.Uid(), failed.Uid());
            LogFailureNotRecorded(e, name, ns, error);
            await PublishFailureNotRecordedAsync(singleton, failed, error, ct);
            return null;
        }
        catch (Exception e) when (IsTransient(e, ct))
        {
            var error = e is HttpOperationException h ? $"HTTP {(int)h.Response.StatusCode}" : e.GetType().Name;

            // WriteStatusAsync left singleton.Status as it is stored.
            var heldSince = holds.HeldSince(singleton.Uid(), failed.Uid()) ?? now;
            var hold = FailureHold(singleton.Status, failed, Compute(singleton), now, heldSince);
            if (hold > TimeSpan.Zero)
            {
                LogFailureHeld(e, name, ns, failed.Name(), error, (int)Math.Ceiling(hold.TotalSeconds));
                if (holds.Start(singleton.Uid(), failed.Uid(), now))
                {
                    await PublishAsync(singleton, "FailureNotRecorded",
                        $"Pod {failed.Name()} failed, but the failure could not be recorded in status ({error}). The failed pod is kept for up to {(int)Math.Ceiling(hold.TotalSeconds)}s, as long as the crash-loop back-off would have held its replacement, then replaced anyway.",
                        EventType.Warning, ct);
                }

                // Retried sooner than the hold ends: the status write may work by then.
                return new Held(hold < SingletonReconciler.RequeueBlocked ? hold : SingletonReconciler.RequeueBlocked);
            }

            // The hold is over, but its entry stays until the pod is gone (the post-execute Forget):
            // if the delete fails, the next pass still measures from the original start, holds for
            // zero and deletes again, rather than starting a fresh hold with a new event.
            if (singleton.Status?.LastFailedPodUid is { } counted && counted == failed.Uid())
            {
                // Already counted by an earlier write: nothing is lost by deleting it.
                return null;
            }

            LogFailureNotRecorded(e, name, ns, error);
            if (holds.Expire(singleton.Uid(), failed.Uid()))
            {
                await PublishFailureNotRecordedAsync(singleton, failed, error, ct);
            }

            return null;
        }
    }

    /// <summary>
    /// How much longer a failed pod whose failure cannot be recorded is kept: the back-off the
    /// failure earns (from the status it would have written: the streak's own rules, so a pod that
    /// ran long enough to reset the streak, or the first failure, earns none), counted both from when
    /// the pod ended, by the kubelet's timestamps, and from when this operator started holding it, by
    /// its own clock. Whichever runs out first ends the hold, so a node clock running ahead of the
    /// operator's cannot stretch it: the hold never exceeds that back-off, at most
    /// <see cref="SingletonReconciler.BackoffMax"/>, per operator process. Zero when the failure is
    /// already counted, or when nothing says when the pod ended (its creation time is the fallback: it
    /// ended after that).
    /// </summary>
    /// <param name="heldSince">When this operator started holding the pod (<see cref="FailureHolds"/>); <paramref name="now"/> on the first pass.</param>
    internal static TimeSpan FailureHold(V1SingletonStatus? stored, V1Pod failed, V1SingletonStatus intended, DateTime now, DateTime heldSince)
    {
        if (stored?.LastFailedPodUid is { } counted && counted == failed.Uid())
        {
            return TimeSpan.Zero;
        }

        var earned = intended.BackoffUntil is { } until && until > now ? until - now : TimeSpan.Zero;
        if ((StatusCalculator.EndedAt(failed) ?? failed.Metadata?.CreationTimestamp) is not { } ended)
        {
            return TimeSpan.Zero;
        }

        // A pod that ended "in the future" (a node clock ahead of ours) counts as just ended; it would
        // do so on every pass for as long as the skew lasts, which the operator's own start time
        // bounds. A start time "in the future" cannot happen (it is an earlier now), but counts as 0.
        var sinceEnded = now > ended ? now - ended : TimeSpan.Zero;
        var sinceHeld = now > heldSince ? now - heldSince : TimeSpan.Zero;
        var since = sinceEnded > sinceHeld ? sinceEnded : sinceHeld;
        return earned > since ? earned - since : TimeSpan.Zero;
    }

    private Task PublishFailureNotRecordedAsync(V1Singleton singleton, V1Pod failed, string error, CancellationToken ct) =>
        PublishAsync(singleton, "FailureNotRecorded",
            $"Pod {failed.Name()} failed, but the failure could not be recorded in status ({error}). The failed pod is replaced anyway, and the crash-loop back-off does not count this failure.",
            EventType.Warning, ct);

    /// <summary>Pods asked for per page of the pod list; bounds what one reconcile holds in memory.</summary>
    internal const int PodListPageSize = 250;

    /// <summary>
    /// The pods in the namespace that use one of the claims, read only when a pod is about to be
    /// created for a Singleton with claims: no pod is created while another one still mounts a
    /// claim. Unlike the node and unreferenced-claims reads this one guards a safety rule, so a
    /// failure is reported as <see cref="PodsUnknown"/> (creation waits) and never as an empty
    /// list (creation proceeds).
    /// </summary>
    private async Task<PodsObservation> ObservePodsAsync(V1Singleton singleton, PodState pod, DateTime now, CancellationToken ct)
    {
        // Suspended: no pod is created, so who uses the claims does not matter. The same holds
        // while a crash-loop back-off is in force (Decide answers BackOff before it looks at the
        // pods), which keeps a crash-looping Singleton from listing the namespace on every requeue.
        // A deleting Singleton creates nothing either.
        if (pod.Value is not NoPod || PodBuilder.Volumes(singleton).Count == 0 || SingletonReconciler.IsSuspended(singleton)
            || singleton.Metadata.DeletionTimestamp is not null
            || SingletonReconciler.BackOffRemaining(singleton, now) is not null)
        {
            return new PodsNotRead();
        }

        try
        {
            return new PodsListed(await ListClaimUsersAsync(singleton, ct));
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            LogPodListFailed(e, singleton.Name(), singleton.Namespace());
            return e is HttpOperationException { Response: { } response } http
                ? new PodsUnknown($"HTTP {(int)response.StatusCode}: {ApiMessage(http)}", Forbidden: response.StatusCode is HttpStatusCode.Forbidden)
                : new PodsUnknown($"{e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Pages through the namespace's pods and returns those that mount one of the Singleton's
    /// claims (see <see cref="SingletonReconciler.ClaimUsers"/>), stopping at the first page that
    /// has one: a single user is enough to wait, and only the users are kept, so a namespace with
    /// thousands of pods costs one page of memory, not the whole list. Returns empty only after the
    /// last page. Throws on any failure, so a partial list is never taken for a complete one.
    /// </summary>
    private async Task<IReadOnlyList<V1Pod>> ListClaimUsersAsync(V1Singleton singleton, CancellationToken ct)
    {
        // Pages of one list are served from one snapshot (the first page's resourceVersion), so
        // paging sees exactly the pods a single list would. No resourceVersion=0: a watch-cache
        // read may be stale (missing a just-created user) and the API server ignores limit with it.
        // The phase selector only drops pods ClaimUsers ignores anyway (all containers have ended;
        // a pod with no phase yet still matches); the volumes cannot be selected server side.
        const string notTerminal = "status.phase!=Succeeded,status.phase!=Failed";
        var (name, ns) = (singleton.Name(), singleton.Namespace());
        var restartsLeft = 1;
        string? next = null;
        while (true)
        {
            V1PodList page;
            try
            {
                page = await client.ApiClient.CoreV1.ListNamespacedPodAsync(
                    ns, continueParameter: next, fieldSelector: notTerminal, limit: PodListPageSize, cancellationToken: ct);
            }
            catch (HttpOperationException e) when (next is not null && e.Response?.StatusCode is HttpStatusCode.Gone && restartsLeft > 0)
            {
                restartsLeft--;
                // The continue token expired (its snapshot was compacted away) between two pages.
                // The pages read so far cannot be combined with a newer snapshot (the 410's own
                // inconsistent continue token is not used either), so the list starts again from
                // the first page, once. A second expiry propagates and the list counts as failed.
                LogPodListRestarted(name, ns);
                next = null;
                continue;
            }

            var users = SingletonReconciler.ClaimUsers(singleton, page.Items ?? []).Select(u => u.PodName).ToHashSet(StringComparer.Ordinal);
            if (users.Count > 0)
            {
                return [.. page.Items!.Where(p => users.Contains(p.Metadata.Name))];
            }

            next = page.Metadata?.ContinueProperty;
            if (string.IsNullOrEmpty(next))
            {
                return [];
            }
        }
    }

    /// <summary>
    /// The pod's node, looked up only when it matters: a ready pod proves its node is reporting
    /// (the node controller marks pods not ready when a node is lost), so the common case costs no
    /// extra request.
    /// </summary>
    private async Task<NodeState> ObserveNodeAsync(V1Singleton singleton, V1Pod? pod, CancellationToken ct)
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
            // without nodes/get) stop the rest of the reconcile. A refusal does not go away by
            // retrying, though, and quietly disables node-loss recovery: when the Singleton has
            // recovery on, it is carried to the status (Ready says so) and a Forbidden event.
            // NodeStep treats it exactly as a node that was not checked; only the status differs.
            LogNodeReadFailed(e, nodeName);
            return e is HttpOperationException { Response.StatusCode: HttpStatusCode.Forbidden } forbidden && recoveryDefaults.For(singleton).Enabled
                ? new NodeForbidden(nodeName, $"HTTP 403: {ApiMessage(forbidden)}")
                : new NodeNotChecked();
        }
    }

    public Task<ReconciliationResult<V1Singleton>> DeletedAsync(V1Singleton singleton, CancellationToken cancellationToken)
    {
        // Rule 10: owner references hand the pod (and a non-retained claim) to the garbage collector.
        heartbeat.Beat();
        metrics.Phase(singleton.Uid(), null);
        metrics.OwnershipRejected(singleton.Uid(), false);
        holds.Forget(singleton.Uid());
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
                            ? $"PersistentVolumeClaim {o.Claim.Name()} will be deleted with the Singleton (retainOnDelete: false)"
                            : $"PersistentVolumeClaim {o.Claim.Name()} will be kept when the Singleton is deleted",
                        EventType.Normal, ct);
                    return new Applied();

                case CreatePod c:
                    var created = await client.CreateAsync(c.Pod, ct);
                    await PublishAsync(singleton, c.IsRestart ? "PodRestarted" : "PodCreated",
                        c.IsRestart ? $"Created replacement pod {c.Pod.Name()}" : $"Created pod {c.Pod.Name()}", EventType.Normal, ct);
                    return new Applied(created);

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
                    var previousOwner = SingletonReconciler.PreviousOwnerUid(f.Pod.Metadata, singleton);
                    if (previousOwner is not null && await PreviousOwnerLiveAsync(singleton, previousOwner, ct) is { } live)
                    {
                        // The decision came from a copy of the Singleton that is out of date, or the
                        // pod's owner is not gone after all: never force-delete a pod a live Singleton owns.
                        LogPreviousOwnerLive(singleton.Name(), singleton.Namespace(), f.Pod.Name(), previousOwner, live);
                        return new Held(SingletonReconciler.RequeueBlocked);
                    }

                    await ForceDeletePodAsync(f.Pod, ct);
                    var after = singleton.Metadata.DeletionTimestamp is not null
                        ? "the Singleton's deletion can finish"
                        : SingletonReconciler.IsSuspended(singleton)
                            ? "it is not recreated while the Singleton is suspended"
                            : previousOwner is not null
                                ? "this Singleton's pod is created on another node"
                                : "it is recreated on another node";
                    var which = previousOwner is null
                        ? $"pod {f.Pod.Name()}"
                        : $"pod {f.Pod.Name()} of an earlier, deleted Singleton with this name (owner UID {previousOwner})";
                    var deadline = f.Pod.Metadata.DeletionTimestamp?.ToString("u", CultureInfo.InvariantCulture);
                    await PublishAsync(singleton, "NodeLost",
                        SingletonReconciler.EvictedAt(f.Pod) is { } evictedAt
                            ? $"Node {f.NodeName} not responding since {f.LostSince.ToString("u", CultureInfo.InvariantCulture)}; {which} was evicted at {evictedAt.ToString("u", CultureInfo.InvariantCulture)}, and its eviction, its deletion deadline {deadline} and the loss, each plus the timeout, have passed, so it was force-deleted (nodeLossRecovery) and {after}"
                            : SingletonReconciler.EvictedByTaintManager(f.Pod)
                                ? $"Node {f.NodeName} not responding since {f.LostSince.ToString("u", CultureInfo.InvariantCulture)}; {which} was evicted, and its deletion deadline {deadline} and the loss, each plus the timeout, have passed, so it was force-deleted (nodeLossRecovery) and {after}"
                                : $"Node {f.NodeName} not responding since {f.LostSince.ToString("u", CultureInfo.InvariantCulture)}; {which} was deleted without a taint-manager eviction, and its deletion deadline {deadline} and its unreachable toleration after the loss, each plus the timeout, have passed, so it was force-deleted (nodeLossRecovery) and {after}",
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

    /// <summary>
    /// Before a pod left by an earlier Singleton of this name is force-deleted: checks against the API
    /// server, not the copy the decision came from, that this Singleton is the live one of its name
    /// (same UID) and that no Singleton in the namespace has the pod's owner UID.
    /// </summary>
    /// <returns>Null when the owner is gone; otherwise why the pod must be left alone.</returns>
    private async Task<string?> PreviousOwnerLiveAsync(V1Singleton singleton, string ownerUid, CancellationToken ct)
    {
        var singletons = await client.ListAsync<V1Singleton>(singleton.Namespace(), cancellationToken: ct);
        if (singletons.FirstOrDefault(s => s.Uid() == ownerUid) is { } owner)
        {
            return $"Singleton {owner.Name()} with the pod's owner UID exists";
        }

        var current = singletons.FirstOrDefault(s => s.Name() == singleton.Name());
        return current is null
            ? "this Singleton no longer exists"
            : current.Uid() != singleton.Uid()
                ? $"the Singleton named {singleton.Name()} now has UID {current.Uid()}"
                : current.Metadata.DeletionTimestamp is not null
                    ? "this Singleton is being deleted"
                    : null;
    }

    private async Task ForceDeletePodAsync(V1Pod pod, CancellationToken ct)
    {
        // Only reached when the Singleton opted into node-loss recovery, the node is lost, the pod was
        // evicted (or deleted without an eviction), and its deadline plus the timeout has passed. The pod
        // is this Singleton's own, or one an earlier, deleted Singleton of the same name left behind
        // (checked by PreviousOwnerLiveAsync first). Grace period 0 removes the
        // object without waiting for the (unreachable) kubelet; the UID precondition still
        // guarantees only this exact pod is removed.
        await client.ApiClient.CoreV1.DeleteNamespacedPodAsync(
            pod.Name(),
            pod.Namespace(),
            new V1DeleteOptions { GracePeriodSeconds = 0, Preconditions = new V1Preconditions { Uid = pod.Uid() } },
            cancellationToken: ct);
    }

    /// <summary>
    /// Claims labelled for this Singleton that no current storage entry refers to. Only needed to
    /// release them (they are always kept when the Singleton is deleted); best-effort, like the node read.
    /// </summary>
    /// <returns>
    /// The claims, or null when they were not listed (the Singleton is being deleted) or could not
    /// be: "none" would report the claims' owner references in step, and the next good pass would
    /// flip ClaimOwnership back and repeat its event.
    /// </returns>
    private async Task<IReadOnlyList<V1PersistentVolumeClaim>?> ObserveUnreferencedClaimsAsync(V1Singleton singleton, CancellationToken ct)
    {
        // Not listed while the Singleton is being deleted (nothing is released then), so "unknown",
        // not "none": none would turn a Rejected ClaimOwnership InSync, and drop its gauge, just as
        // the garbage collector deletes the claim it warns about.
        if (singleton.Metadata.DeletionTimestamp is not null)
        {
            return null;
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
            return null;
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

    /// <param name="ownershipBefore">The ClaimOwnership condition read before this reconcile's first status write.</param>
    /// <param name="readyBefore">The Ready condition read before this reconcile's first status write.</param>
    private async Task<TimeSpan> RecordAsync(V1Singleton singleton, V1Condition? ownershipBefore, V1Condition? readyBefore, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim>? unreferenced, PodsObservation podsInNamespace, IReadOnlyList<OwnershipRefusal> refusals, NodeState node, ReconcileAction action, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var nodeForbidden = node.Value as NodeForbidden;
        var written = await WriteStatusAsync(singleton, s => StatusCalculator.Compute(s, pod, claims, podsInNamespace, unreferenced, refusals, action, now, nodeForbidden), ct);
        await PublishOwnershipRejectedAsync(singleton, ownershipBefore, written, ct);

        // A refused node read that disables node-loss recovery: a warning when it appears in Ready
        // or its message changes, like the other refused reads; retries stay quiet. A ready pod's
        // node is not read, so Ready leaves NodeForbidden during a ready spell and the warning
        // comes again when the pod is next not ready (the README says so).
        if (ReadyCondition(written) is { Reason: "NodeForbidden" } blind
            && (readyBefore is not { Reason: "NodeForbidden" } || readyBefore.Message != blind.Message))
        {
            await PublishAsync(singleton, "Forbidden", blind.Message, EventType.Warning, ct);
        }

        // A refused pod list (a role without pods/list) keeps a Singleton with claims from ever
        // starting, so it gets the same Forbidden warning as the other refused reads: when Ready
        // changes to ClaimUsersUnknown for it or its message changes. Transient list failures
        // (timeouts, 429, 5xx) only show in Ready, as they clear by themselves.
        if (podsInNamespace.Value is PodsUnknown { Forbidden: true }
            && ReadyCondition(written) is { Reason: "ClaimUsersUnknown" } unlisted
            && (readyBefore is not { Reason: "ClaimUsersUnknown" } || readyBefore.Message != unlisted.Message))
        {
            await PublishAsync(singleton, "Forbidden", unlisted.Message, EventType.Warning, ct);
        }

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

    private static V1Condition? ReadyCondition(V1SingletonStatus? status) =>
        status?.Conditions.FirstOrDefault(c => c.Type == SingletonConstants.Conditions.Ready);

    private static V1Condition? OwnershipCondition(V1SingletonStatus? status) =>
        status?.Conditions.FirstOrDefault(c => c.Type == SingletonConstants.Conditions.ClaimOwnership);

    private static bool OwnershipRejected(V1SingletonStatus? status) =>
        OwnershipCondition(status) is { Status: "False", Reason: "Rejected" };

    /// <summary>
    /// A ClaimOwnershipRejected warning once, when the refusal appears or its message changes; the
    /// retries on later reconciles stay quiet.
    /// </summary>
    /// <param name="before">The ClaimOwnership condition read before the status write, which replaces singleton.Status.</param>
    private async Task PublishOwnershipRejectedAsync(V1Singleton singleton, V1Condition? before, V1SingletonStatus? written, CancellationToken ct)
    {
        if (OwnershipCondition(written) is { Reason: "Rejected" } rejected
            && (before is not { Reason: "Rejected" } || before.Message != rejected.Message))
        {
            await PublishAsync(singleton, "ClaimOwnershipRejected", rejected.Message, EventType.Warning, ct);
        }
    }

    /// <param name="podGone">The refused action was a pod create, so no pod exists (its node and IP are cleared).</param>
    /// <param name="refusals">Owner-reference patches refused earlier in this reconcile: ClaimOwnership reports them too.</param>
    /// <param name="ownershipBefore">The ClaimOwnership condition read before this reconcile's first status write.</param>
    private async Task<TimeSpan> RecordRejectionAsync(V1Singleton singleton, V1Condition? ownershipBefore, Rejected rejected, bool podGone, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim>? unreferenced, IReadOnlyList<OwnershipRefusal> refusals, CancellationToken ct)
    {
        var (name, ns) = (singleton.Name(), singleton.Namespace());
        LogRejected(name, ns, rejected.StatusCode, rejected.Message);
        await PublishAsync(singleton, "Rejected", rejected.Message, EventType.Warning, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var written = await WriteStatusAsync(singleton, s => StatusCalculator.Rejected(s, rejected.Message, now, podGone, claims, unreferenced, refusals), ct);
        await PublishOwnershipRejectedAsync(singleton, ownershipBefore, written, ct);
        return SingletonReconciler.RequeueBlocked;
    }

    /// <summary>
    /// Reports a refused observe read: Ready=False with reason Forbidden, and a Forbidden warning
    /// event when the Singleton does not already carry this exact message, so retries every
    /// <see cref="SingletonReconciler.RequeueBlocked"/> neither rewrite the status nor add events.
    /// Once the permission is granted the next reconcile observes normally and replaces it.
    /// </summary>
    private async Task<TimeSpan> RecordReadForbiddenAsync(V1Singleton singleton, string message, CancellationToken ct)
    {
        var (name, ns) = (singleton.Name(), singleton.Namespace());
        LogReadForbidden(name, ns, message);
        metrics.Reconciled("Unknown", "Error");
        try
        {
            var ready = singleton.Status?.Conditions.FirstOrDefault(c => c.Type == SingletonConstants.Conditions.Ready);
            if (ready is not { Reason: "Forbidden" } || ready.Message != message)
            {
                await PublishAsync(singleton, "Forbidden", message, EventType.Warning, ct);
            }

            var now = clock.GetUtcNow().UtcDateTime;
            await WriteStatusAsync(singleton, s => StatusCalculator.Forbidden(s, message, now), ct);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            // The status write may be refused too (the same trimmed role): the log and the event
            // are all that can be done, and the retry below still runs.
            LogReconcileFailed(e, name, ns);
        }

        return SingletonReconciler.RequeueBlocked;
    }

    /// <summary>
    /// Waits before each resend of a status write that failed transiently (5xx, 429, timeout,
    /// network): 1.75 seconds in all, so a short API-server hiccup does not lose what the reconcile
    /// just did, while a longer outage still ends the reconcile (it is retried later).
    /// </summary>
    internal static readonly TimeSpan[] StatusWriteRetryDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)];

    /// <summary>
    /// The most one status write may take, its attempts, waits and 409 re-reads included. Without it
    /// an API server that accepts connections but does not answer would hold each attempt for the
    /// HTTP client's own timeout (100 s by default), several times over.
    /// </summary>
    internal static readonly TimeSpan StatusWriteBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Writes status computed from the Singleton. On a 409 (our copy is stale, e.g. the spec was
    /// edited meanwhile) the Singleton is re-read and the status recomputed from the fresh copy, so
    /// increments such as restartCount are never lost and never applied twice. A transient failure
    /// is retried after <see cref="StatusWriteRetryDelays"/> by resending the same object, with the
    /// same resourceVersion: if the failed attempt did reach the API server (a timeout after the
    /// commit), the resend gets a 409 and the status is recomputed from the stored copy, which
    /// already carries the increment (the UID keys in <see cref="StatusCalculator"/> make that
    /// recompute a no-op). The re-read after a 409 is retried the same way, from the same retries.
    /// The whole write, attempts and waits included, ends within <see cref="StatusWriteBudget"/>.
    /// Cancellation (shutdown, lost leadership) ends the waits at once.
    /// </summary>
    /// <returns>The status now stored, or null when it could not be written.</returns>
    /// <exception cref="Exception">
    /// A failure that is not a 409 or 404, once it is not transient or the retries or the budget are
    /// used up. An attempt cut off by the budget ends in an <see cref="OperationCanceledException"/>
    /// although <paramref name="ct"/> was not cancelled, which callers treat as transient.
    /// </exception>
    private async Task<V1SingletonStatus?> WriteStatusAsync(V1Singleton singleton, Func<V1Singleton, V1SingletonStatus> compute, CancellationToken ct)
    {
        // The status is sent on the Singleton itself. When it is not stored, the Singleton goes back
        // to the status it came with, so a later write in this reconcile computes from what is
        // stored rather than from a status that never got there.
        var original = singleton.Status;
        try
        {
            var written = await WriteStatusCoreAsync(singleton, compute, ct);
            if (written is null)
            {
                singleton.Status = original;
            }

            return written;
        }
        catch
        {
            singleton.Status = original;
            throw;
        }
    }

    private async Task<V1SingletonStatus?> WriteStatusCoreAsync(V1Singleton singleton, Func<V1Singleton, V1SingletonStatus> compute, CancellationToken ct)
    {
        const int conflictAttempts = 3;
        var (name, ns) = (singleton.Name(), singleton.Namespace());

        // Every request and wait below runs under the budget. Once it is spent, an attempt in flight
        // is cancelled (a cancellation the caller did not ask for, so it counts as transient for the
        // caller) and no further retry starts.
        var deadline = clock.GetUtcNow() + StatusWriteBudget;
        using var budget = new CancellationTokenSource(StatusWriteBudget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var token = linked.Token;
        var current = singleton;
        var conflicts = 0;
        var transientRetries = 0;
        V1SingletonStatus? status = null;
        while (true)
        {
            if (status is null)
            {
                status = compute(current);
                metrics.Phase(singleton.Uid(), status.Phase);
                metrics.OwnershipRejected(singleton.Uid(), OwnershipRejected(status));
                if (current.Status is { } existing && StatusCalculator.Equivalent(existing, status))
                {
                    singleton.Status = existing;
                    return existing;
                }

                current.Status = status;
            }

            try
            {
                await client.UpdateStatusAsync(current, token);
                // Later writes in this reconcile start from what is stored.
                singleton.Status = status;
                return status;
            }
            catch (HttpOperationException e) when (e.Response.StatusCode is HttpStatusCode.Conflict && ++conflicts < conflictAttempts)
            {
                var fresh = await ReadBackAsync();
                if (fresh is null || fresh.Uid() != singleton.Uid())
                {
                    // Gone, or replaced by a new Singleton of the same name: as for the 404 below.
                    ForgetGauges();
                    return null;
                }

                current = fresh;
                status = null;
            }
            catch (HttpOperationException e) when (e.Response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            {
                // Gone, or still conflicting after retries: the next reconcile recomputes status.
                LogRaced(name, ns, "UpdateStatus", (int)e.Response.StatusCode);
                if (e.Response.StatusCode is HttpStatusCode.NotFound)
                {
                    ForgetGauges();
                }

                return null;
            }
            catch (Exception e) when (CanRetry(e))
            {
                // Resent unchanged: see the summary for why it is not recomputed here.
                await WaitToRetryAsync(e);
            }
        }

        async Task<V1Singleton?> ReadBackAsync()
        {
            while (true)
            {
                try
                {
                    return await client.GetAsync<V1Singleton>(name, ns, token);
                }
                catch (Exception e) when (CanRetry(e))
                {
                    await WaitToRetryAsync(e);
                }
            }
        }

        // Gone: the gauges set above must not outlive it. DeletedAsync clears them too, but may
        // already have run (a reconcile in flight, or a foreground-deletion sweep, can write as the
        // Singleton disappears).
        void ForgetGauges()
        {
            metrics.Phase(singleton.Uid(), null);
            metrics.OwnershipRejected(singleton.Uid(), false);
        }

        // A retry starts only if its wait ends within the budget.
        bool CanRetry(Exception e) =>
            IsTransient(e, ct)
            && !budget.IsCancellationRequested
            && transientRetries < StatusWriteRetryDelays.Length
            && clock.GetUtcNow() + StatusWriteRetryDelays[transientRetries] < deadline;

        async Task WaitToRetryAsync(Exception e)
        {
            var delay = StatusWriteRetryDelays[transientRetries++];
            LogStatusWriteRetried(e, name, ns, (int)delay.TotalMilliseconds);
            await Task.Delay(delay, clock, token);
        }
    }

    /// <summary>
    /// A failure that may pass by itself: a 5xx or 429 from the API server, a network error, or a
    /// request timeout (which the HTTP client reports as a cancellation of its own).
    /// </summary>
    private static bool IsTransient(Exception e, CancellationToken ct) => e switch
    {
        HttpOperationException { Response: { } response } => (int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.TooManyRequests,
        HttpRequestException or TimeoutException => true,
        OperationCanceledException => !ct.IsCancellationRequested,
        _ => false,
    };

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

    internal static string ApiMessage(HttpOperationException e)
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Singleton {Namespace}/{Name}: API server rejected the owner-reference change on claim {Claim} (HTTP {Status}): {Message}; the rest of the reconcile goes on")]
    private partial void LogOwnershipRejected(string name, string @namespace, string claim, int status, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Singleton {Namespace}/{Name}: a read was refused; retrying later: {Message}")]
    private partial void LogReadForbidden(string name, string @namespace, string message);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Singleton {Namespace}/{Name}: reconcile failed; retrying later")]
    private partial void LogReconcileFailed(Exception e, string name, string @namespace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Singleton {Namespace}/{Name}: pod {Pod} of an earlier Singleton (owner UID {OwnerUid}) is not force-deleted: {Reason}")]
    private partial void LogPreviousOwnerLive(string name, string @namespace, string pod, string ownerUid, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read node {Node}; node-loss handling skipped for this reconcile")]
    private partial void LogNodeReadFailed(Exception e, string node);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to list the claims of Singleton {Name} in {Namespace}; unreferenced claims are not released this time")]
    private partial void LogClaimListFailed(Exception e, string name, string @namespace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to list the pods in {Namespace} for Singleton {Name}; the pod is not created until they can be listed")]
    private partial void LogPodListFailed(Exception e, string name, string @namespace);

    [LoggerMessage(Level = LogLevel.Information, Message = "The pod list for Singleton {Name} in {Namespace} expired between pages (HTTP 410); listing again from the start")]
    private partial void LogPodListRestarted(string name, string @namespace);

    [LoggerMessage(Level = LogLevel.Information, Message = "Singleton {Namespace}/{Name}: status write failed; retrying in {DelayMs} ms")]
    private partial void LogStatusWriteRetried(Exception e, string name, string @namespace, int delayMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Singleton {Namespace}/{Name}: the pod failure could not be recorded in status ({Error}); deleting the failed pod anyway, so the crash-loop back-off does not count it")]
    private partial void LogFailureNotRecorded(Exception e, string name, string @namespace, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Singleton {Namespace}/{Name}: the failure of pod {Pod} could not be recorded in status ({Error}); keeping the failed pod for up to {HoldSeconds}s, then deleting it anyway")]
    private partial void LogFailureHeld(Exception e, string name, string @namespace, string pod, string error, int holdSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to publish event {Reason}")]
    private partial void LogEventFailed(Exception e, string reason);
}

/// <summary>The action was carried out.</summary>
/// <param name="Created">The pod as the API server created it (with its UID), for a <see cref="CreatePod"/>.</param>
internal sealed record Applied(V1Pod? Created = null);

/// <summary>The world changed between observe and execute (409/404). Observe again.</summary>
internal sealed record AlreadyChanged;

/// <summary>The API server refused the request for a reason retrying will not fix by itself.</summary>
internal sealed record Rejected(int StatusCode, string Message);

/// <summary>
/// A failed pod is kept, not deleted, because its failure could not be recorded yet (see
/// SingletonController.RecordFailureFirstAsync). Reconcile again after <paramref name="RequeueAfter"/>.
/// </summary>
internal sealed record Held(TimeSpan RequeueAfter);

internal union ExecutionOutcome(Applied, AlreadyChanged, Rejected, Held);
