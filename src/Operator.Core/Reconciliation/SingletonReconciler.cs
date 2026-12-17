using k8s.Models;
using SingletonOperator.Core.Entities;

namespace SingletonOperator.Core.Reconciliation;

/// <summary>
/// The pure decision core: observed world in, one action out. No I/O; the clock is a parameter.
/// Every switch below is exhaustive with no default arm, so adding a case to a union
/// is a compile error (CS8509, an error under TreatWarningsAsErrors) until it is handled here.
/// </summary>
public static class SingletonReconciler
{
    public static readonly TimeSpan RequeueFast = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan RequeueTerminating = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RequeueBlocked = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RequeueSteady = TimeSpan.FromMinutes(5);

    /// <summary>Second failure in a row waits this long; each further failure doubles it.</summary>
    public static readonly TimeSpan BackoffBase = TimeSpan.FromSeconds(10);

    /// <summary>Upper bound of the restart back-off.</summary>
    public static readonly TimeSpan BackoffMax = TimeSpan.FromMinutes(5);

    /// <summary>A pod that ran at least this long before failing resets the failure streak.</summary>
    public static readonly TimeSpan HealthyUptime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Delay before the replacement for the <paramref name="consecutiveFailures"/>-th failure in a row.
    /// The first failure is replaced at once; then 10s, 20s, 40s, ... capped at <see cref="BackoffMax"/>.
    /// </summary>
    public static TimeSpan Backoff(int consecutiveFailures)
    {
        if (consecutiveFailures <= 1)
        {
            return TimeSpan.Zero;
        }

        var exponent = Math.Min(consecutiveFailures - 2, 16);
        var delay = BackoffBase * Math.Pow(2, exponent);
        return delay < BackoffMax ? delay : BackoffMax;
    }

    /// <summary>Classify the pod named after the Singleton.</summary>
    /// <param name="singleton">The owner.</param>
    /// <param name="pod">The pod with name == singleton name, or null when there is none.</param>
    public static PodState ObservePod(V1Singleton singleton, V1Pod? pod)
    {
        if (pod is null)
        {
            return new NoPod();
        }

        // Terminating wins over everything: the object still exists, so nothing may replace it.
        if (pod.Metadata.DeletionTimestamp is not null)
        {
            return new PodTerminating(pod);
        }

        // Ours means: controlled by this Singleton (by UID) AND carrying our label. A pod someone
        // else created with a forged owner reference but without the label is never adopted.
        if (!IsOwnPod(pod.Metadata, singleton))
        {
            return new PodForeign(pod);
        }

        if (pod.Status?.Phase is "Failed" or "Succeeded")
        {
            return new PodFailed(pod);
        }

        var actual = pod.Metadata.Annotations?.TryGetValue(SingletonConstants.TemplateHashAnnotation, out var h) == true ? h : null;
        return PodBuilder.IsCurrentHash(singleton, actual) ? new PodRunning(pod) : new PodDrifted(pod, actual, PodBuilder.TemplateHash(singleton));
    }

    /// <summary>Classify the claim of one storage entry.</summary>
    /// <param name="singleton">The owner.</param>
    /// <param name="volume">The storage entry.</param>
    /// <param name="claim">The claim named by <see cref="PvcBuilder.ClaimName"/>, or null when there is none.</param>
    public static ObservedClaim ObservePvc(V1Singleton singleton, V1SingletonStorage volume, V1PersistentVolumeClaim? claim) =>
        new(volume, ClassifyClaim(singleton, claim));

    private static PvcState ClassifyClaim(V1Singleton singleton, V1PersistentVolumeClaim? claim)
    {
        if (claim is null)
        {
            return new PvcMissing();
        }

        if (claim.Metadata.DeletionTimestamp is not null)
        {
            return new PvcTerminating(claim);
        }

        // Owned by something other than a Singleton (e.g. a StatefulSet's claim, which the
        // StatefulSet's deletion garbage-collects): mounting it would tie this Singleton's data to
        // that owner's lifetime. Refused, never stripped: the owner may still be in use. References
        // to other Singletons are dropped on adoption instead (OwnershipStep).
        if (ForeignOwner(claim) is not null)
        {
            return new PvcForeign(claim);
        }

        // A claim we created always carries our label. Owner references alone cannot tell,
        // because a retained claim deliberately has none.
        if (claim.Metadata.Labels?.TryGetValue(SingletonConstants.SingletonLabel, out var owner) != true
            || owner != singleton.Metadata.Name)
        {
            return new PvcForeign(claim);
        }

        return claim.Status?.Phase == "Bound" ? new PvcBound(claim) : new PvcPending(claim);
    }

    /// <summary>The claim's first owner reference that is not a Singleton, or null when there is none.</summary>
    public static V1OwnerReference? ForeignOwner(V1PersistentVolumeClaim claim) =>
        claim.Metadata.OwnerReferences?.FirstOrDefault(o =>
            o.Kind != SingletonConstants.Kind
            || o.ApiVersion?.StartsWith(SingletonConstants.Group + "/", StringComparison.Ordinal) != true);

    /// <summary>
    /// Pods other than this Singleton's own that mount one of its claims and may still be running
    /// (terminating pods count: their containers can still write).
    /// </summary>
    /// <param name="singleton">The owner.</param>
    /// <param name="pods">The pods in the Singleton's namespace.</param>
    public static IReadOnlyList<ClaimUser> ClaimUsers(V1Singleton singleton, IEnumerable<V1Pod> pods)
    {
        var name = singleton.Metadata.Name;
        var claimNames = PodBuilder.Volumes(singleton).Select(v => PvcBuilder.ClaimName(name, v)).ToHashSet(StringComparer.Ordinal);
        if (claimNames.Count == 0)
        {
            return [];
        }

        var users = new List<ClaimUser>();
        foreach (var pod in pods.Where(p => p.Metadata.Name != name && p.Status?.Phase is not ("Succeeded" or "Failed")))
        {
            foreach (var volume in pod.Spec?.Volumes ?? [])
            {
                if (volume.PersistentVolumeClaim?.ClaimName is { } claim && claimNames.Contains(claim))
                {
                    users.Add(new ClaimUser(claim, pod.Metadata.Name));
                }
            }
        }

        return users;
    }

    /// <summary>
    /// Why a new pod must not be created yet because of who uses the claims, or null when nothing
    /// stands in the way: <see cref="WaitReason.ClaimInUse"/> when another pod mounts one,
    /// <see cref="WaitReason.ClaimUsersUnknown"/> when the pods are not known. A Singleton without
    /// claims never depends on the pod list.
    /// </summary>
    public static WaitReason? ClaimBlock(V1Singleton singleton, PodsObservation pods)
    {
        if (PodBuilder.Volumes(singleton).Count == 0)
        {
            return null;
        }

        return pods switch
        {
            PodsListed listed => ClaimUsers(singleton, listed.Pods).Count > 0 ? WaitReason.ClaimInUse : null,
            PodsUnknown => WaitReason.ClaimUsersUnknown,
            // Not read although the decision needs it: the observer and this rule disagree about
            // when the list matters. Never read as "no other users".
            PodsNotRead => WaitReason.ClaimUsersUnknown,
        };
    }

    /// <summary>Classify the node the pod is bound to.</summary>
    /// <param name="nodeName">The pod's spec.nodeName, or null when unscheduled or not checked.</param>
    /// <param name="node">The Node object, or null when it does not exist.</param>
    public static NodeState ObserveNode(string? nodeName, V1Node? node)
    {
        if (string.IsNullOrEmpty(nodeName))
        {
            return new NodeNotChecked();
        }

        if (node is null)
        {
            return new NodeLost(nodeName, null, null);
        }

        // Ready=Unknown: the node controller stopped hearing from the kubelet. Ready=False still
        // means a live kubelet that manages (and can stop) the pod's containers.
        var ready = node.Status?.Conditions?.FirstOrDefault(c => c.Type == "Ready");
        if (ready?.Status != "Unknown")
        {
            return new NodeReachable();
        }

        // The eviction taint is Kubernetes' own "evict from this node now" signal, and the one an
        // eviction pause withholds. The node lifecycle controller always stamps timeAdded; should
        // it be missing, the loss time stands in (the taint cannot predate the loss it reports).
        var taint = node.Spec?.Taints?.FirstOrDefault(t => t.Key == UnreachableTaint && t.Effect == "NoExecute");
        var evictingSince = taint is null ? (DateTime?)null : taint.TimeAdded ?? ready.LastTransitionTime;
        return new NodeLost(nodeName, ready.LastTransitionTime, evictingSince);
    }

    /// <summary>Decide the single next step.</summary>
    /// <param name="singleton">The Singleton as last read.</param>
    /// <param name="pod">Observed pod.</param>
    /// <param name="claims">Observed claims, one per spec.storage entry.</param>
    /// <param name="node">Observed node of the pod.</param>
    /// <param name="recovery">Operator-wide node-loss recovery defaults: a pod evicted from a lost node is force-deleted once its deletionTimestamp plus the timeout has passed.</param>
    /// <param name="now">Current time (UTC); the restart back-off and the node-loss deadline depend on it.</param>
    public static ReconcileAction Decide(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, NodeState node, NodeLossRecoveryPolicy recovery, DateTime now) =>
        Decide(singleton, pod, claims, [], node, recovery, now);

    /// <inheritdoc cref="Decide(V1Singleton, PodState, IReadOnlyList{ObservedClaim}, NodeState, NodeLossRecoveryPolicy, DateTime)"/>
    /// <param name="unreferenced">
    /// Claims labelled for this Singleton that no current storage entry refers to (an entry was
    /// removed or renamed, or its claimName changed). Only their owner reference is managed: they
    /// are always released (retainOnDelete defaults to true, and the entry that may have said
    /// otherwise is gone), so a claim is only ever deleted with the Singleton while an entry asks for it.
    /// </param>
    public static ReconcileAction Decide(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim> unreferenced, NodeState node, NodeLossRecoveryPolicy recovery, DateTime now) =>
        // These overloads predate the claim-in-use check: their callers have no other pods.
        Decide(singleton, pod, claims, unreferenced, new PodsListed([]), node, recovery, now);

    /// <inheritdoc cref="Decide(V1Singleton, PodState, IReadOnlyList{ObservedClaim}, IReadOnlyList{V1PersistentVolumeClaim}, NodeState, NodeLossRecoveryPolicy, DateTime)"/>
    /// <param name="podsInNamespace">
    /// The pods in the Singleton's namespace, read only while there is no pod and the Singleton has
    /// claims. No pod is created while another one still uses a claim (see <see cref="ClaimUsers"/>),
    /// nor while that cannot be known (<see cref="PodsUnknown"/>, <see cref="PodsNotRead"/>).
    /// </param>
    /// <param name="refusedOwnership">
    /// Claims whose <see cref="SetPvcOwnership"/> patch the API server refused earlier in this
    /// reconcile. Their owner-reference change is skipped, so the rest of the decision (the pod)
    /// goes ahead; see <see cref="OwnershipStep"/> for the one case that still blocks a new pod.
    /// </param>
    /// <remarks>
    /// Here <paramref name="unreferenced"/> may be null: the claims could not be listed. Nothing is
    /// released then, and the ClaimOwnership condition keeps its last value instead of reporting
    /// the claims in step.
    /// </remarks>
    public static ReconcileAction Decide(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim>? unreferenced, PodsObservation podsInNamespace, NodeState node, NodeLossRecoveryPolicy recovery, DateTime now, IReadOnlyList<OwnershipRefusal>? refusedOwnership = null)
    {
        var refused = refusedOwnership ?? [];

        // The Singleton itself is going away: garbage collection owns cleanup from here, with one
        // exception. Under foreground deletion the Singleton stays until its pod is gone, and a pod
        // stuck on a lost node never goes by itself; deleting that pod is exactly what the user
        // asked for, so node-loss recovery carries on for our own pod, under the same opt-in and
        // the same gates as for a live Singleton. Never for another pod, never with orphan
        // propagation (the pod is to be kept), never anything else (no create, no claim change).
        if (singleton.Metadata.DeletionTimestamp is not null)
        {
            if (IsForegroundDeleting(singleton) && NodeStep(singleton, pod, node, recovery.For(singleton), now, deleting: true) is { } recover)
            {
                return recover;
            }

            // Only the foreground-deletion sweep reconciles a deleting Singleton (KubeOps does not),
            // so this is how often it looks again.
            return new Wait(WaitReason.SingletonDeleting, RequeueBlocked);
        }

        var next = NextStep(singleton, pod, claims, unreferenced, podsInNamespace, refused, node, recovery, now);

        // Housekeeping, in every state: claims the spec no longer refers to are kept when the
        // Singleton is deleted. Only in place of a wait or a status update, so a refused release never holds up pod
        // creation or replacement. Not in place of a refused hand-over: that wait reports Failed,
        // and a release between two of its passes would make the phase flap.
        if (next.Value is Wait { Reason: not WaitReason.ClaimOwnershipRejected } or UpdateStatus
            && ReleaseStep(singleton, unreferenced ?? [], refused) is { } release)
        {
            return release;
        }

        return next;
    }

    private static ReconcileAction NextStep(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim>? unreferenced, PodsObservation podsInNamespace, IReadOnlyList<OwnershipRefusal> refused, NodeState node, NodeLossRecoveryPolicy recovery, DateTime now)
    {
        // A pod on a lost node comes first: nothing else can make progress while it exists.
        if (NodeStep(singleton, pod, node, recovery.For(singleton), now, deleting: false) is { } nodeStep)
        {
            return nodeStep;
        }

        // Suspended: stop our pod before anything about claims is looked at, so no claim problem
        // can keep a suspended workload running. A graceful, UID-guarded delete, never a force.
        var suspended = IsSuspended(singleton);
        if (suspended && SuspendDelete(singleton, pod) is { } stop)
        {
            return stop;
        }

        // Two entries on one claim would silently share a volume. Admission rejects this; the
        // policy is optional, so the operator refuses too (the running pod, if any, is left alone).
        if (HasDuplicateClaimNames(singleton))
        {
            return new Wait(WaitReason.DuplicateClaimName, RequeueBlocked);
        }

        // Storage first (rule 1): a claim must exist before the pod that mounts it.
        if (StorageStep(singleton, pod, claims, refused, suspended) is { } step)
        {
            return step;
        }

        return pod switch
        {
            // Suspended: no pod is created until spec.suspend is false or removed.
            NoPod when suspended => new Wait(WaitReason.Suspended, RequeueSteady),

            // Crash-loop back-off: a pod that keeps failing is not replaced in a tight loop.
            // A back-off belongs to the spec that kept failing: a changed spec is tried at once.
            NoPod when BackOffRemaining(singleton, now) is { } remaining => new Wait(WaitReason.BackOff, remaining),

            // Two pods on one claim would corrupt its data, and ReadWriteOnce only stops that across
            // nodes (ReadWriteOncePod, the default for new claims, stops it everywhere, but explicit
            // ReadWriteOnce and claims taken over with claimName may not have it). Another pod may still use the claim (e.g. a StatefulSet pod whose claim was just
            // labelled for takeover), so creation waits until it is gone. Fails closed: when the pods
            // could not be listed, nothing proves the claims are free, so creation waits for that too.
            NoPod when ClaimBlock(singleton, podsInNamespace) is { } blocked => new Wait(blocked, RequeueBlocked),

            // Rule 6: build and create. Rule 2: fixed name, never generateName.
            NoPod => new CreatePod(PodBuilder.Build(singleton), IsRestart: singleton.Status?.PodName is not null),

            // Rule 3: the old object still exists (possibly on a lost node). Never create, never force.
            PodTerminating => new Wait(WaitReason.PodTerminating, RequeueTerminating),

            // Rule 4: terminal pods are deleted; the replacement comes on a later reconcile.
            PodFailed f => new DeletePod(f.Pod, DeleteReason.Terminated),

            // Rule 5: Recreate semantics. Delete first, create only once it is gone.
            PodDrifted d => new DeletePod(d.Pod, DeleteReason.SpecChanged),

            PodForeign => new Wait(WaitReason.NameConflict, RequeueBlocked),

            PodRunning => StatusMatches(singleton, pod, claims, unreferenced, refused, node, now)
                ? new Wait(WaitReason.Steady, RequeueSteady)
                : new UpdateStatus(),
        };
    }

    /// <summary>
    /// What to do about our pod on a lost node, if anything. Without recovery: report and wait for a
    /// human (rule 3). With recovery: wait for Kubernetes to evict the pod (its
    /// node.kubernetes.io/unreachable toleration runs out), then for its deletion deadline
    /// (deletionTimestamp, which includes the grace period) plus the timeout, then force-delete it
    /// (UID-guarded) so the normal path recreates it on a healthy node. Every deleted pod also waits
    /// the timeout after the loss (or the eviction taint, or the pod's creation, whichever is latest):
    /// a pod deleted without an eviction its toleration plus the timeout after that, as an eviction would
    /// have, and an evicted one also the timeout after its eviction. No deleted pod is force-deleted while the node lacks the
    /// node.kubernetes.io/unreachable NoExecute taint: that is how an eviction pause shows.
    /// The timeout is a delay, not proof the containers stopped: a partitioned kubelet never sees
    /// the deletion.
    /// </summary>
    /// <remarks>
    /// A terminating pod left by an earlier Singleton of the same name (<see cref="IsPreviousIncarnation"/>:
    /// deleted with background propagation while its node was lost, then recreated) is treated as our
    /// own, under this Singleton's opt-in and exactly the same gates: it is the one thing standing
    /// between this Singleton and its pod, and the Singleton that would have recovered it is gone.
    /// Any other terminating pod on the lost node is never touched, but reported
    /// (<see cref="WaitReason.NodeLostForeignPod"/>) so the status says why nothing moves.
    /// While <paramref name="deleting"/> (foreground deletion), only our own pod is considered.
    /// </remarks>
    private static ReconcileAction? NodeStep(V1Singleton singleton, PodState pod, NodeState node, NodeLossRecoveryPolicy policy, DateTime now, bool deleting)
    {
        if (node.Value is not NodeLost lost)
        {
            return NoStep;
        }

        V1Pod? target = pod switch
        {
            NoPod => null,
            // Not ours: never touched, whatever its node.
            PodForeign => null,
            PodTerminating t => IsOwnPod(t.Pod.Metadata, singleton) || (!deleting && IsPreviousIncarnation(t.Pod.Metadata, singleton)) ? t.Pod : null,
            // A terminal pod is not running anywhere; the normal delete handles it.
            PodFailed => null,
            PodRunning r => r.Pod,
            PodDrifted d => d.Pod,
        };
        if (target is null)
        {
            // Someone else's pod, still terminating on the lost node: it holds the name, so nothing
            // can start until it is gone, and only a human may decide it is safe to remove. A deleted
            // Node object is left to the pod garbage collector (the PodTerminating wait).
            return !deleting && pod.Value is PodTerminating other && other.Pod.Spec?.NodeName == lost.NodeName && lost.Since is not null
                ? Step(new Wait(WaitReason.NodeLostForeignPod, RequeueBlocked))
                : NoStep;
        }

        if (target.Spec?.NodeName != lost.NodeName)
        {
            return NoStep;
        }

        if (!policy.Enabled)
        {
            return Step(new Wait(WaitReason.NodeLost, RequeueBlocked));
        }

        // A deleted Node object is left to Kubernetes' pod garbage collector, which removes pods
        // bound to nonexistent nodes within about a minute. (It is also what an admin does to make a
        // live node re-register, so it is no proof the node is dead.)
        if (lost.Since is not { } since)
        {
            return Step(new Wait(WaitReason.PodTerminating, RequeueTerminating));
        }

        // Not evicted yet: wait for Kubernetes. A drifted pod waits too: a graceful delete of our
        // own would set a deletion deadline without the eviction wait, so a short kubelet blip plus
        // a spec change would end in a force-delete. The replacement uses the current spec anyway.
        if (target.Metadata.DeletionTimestamp is not { } deletion)
        {
            return Step(NeverEvictedWhenUnreachable(target)
                ? new Wait(WaitReason.NodeLostNeverEvicted, RequeueBlocked)
                : new Wait(WaitReason.NodeLostAwaitingEviction, RequeueBlocked));
        }

        // Already force-deleted (by a human, or by us on an earlier pass): the object only waits for
        // its finalizers, and another force-delete would change nothing.
        if (target.Metadata.DeletionGracePeriodSeconds == 0)
        {
            return Step(new Wait(WaitReason.PodTerminating, RequeueTerminating));
        }

        // A pod deleted before its node was lost (a spec change, kubectl delete) was not evicted:
        // its deletion deadline says nothing about the partition, and its containers may still run
        // there. It waits as long as an eviction would have taken, so the delay after the loss is
        // the same either way; a pod Kubernetes would never evict is never force-deleted.
        var evicted = EvictedByTaintManager(target);
        if (!evicted && NeverEvictedWhenUnreachable(target))
        {
            return Step(new Wait(WaitReason.NodeLostNeverEvicted, RequeueBlocked));
        }

        // The eviction pause. A pod that is not deleted yet waits for Kubernetes to evict it, and
        // Kubernetes evicts only from a node with the unreachable NoExecute taint, the taint it
        // withholds (or, in a total outage, removes) while evictions are paused. Every deleted pod
        // is held to the same signal: a pod deleted without an eviction has none to wait for,
        // and a pod evicted just before a pause is one Kubernetes has stopped acting on. A pause
        // is when a control-plane partition is the likelier cause, and a force-delete then is how
        // two copies come to run.
        if (lost.EvictingSince is not { } evicting)
        {
            return Step(new Wait(WaitReason.NodeLostNotEvicting, RequeueBlocked));
        }

        // deletionTimestamp comes from the API server's clock, now from ours; the timeout absorbs
        // the skew. The creation floor keeps a pod pinned to the lost node (tolerationSeconds: 0,
        // timeoutSeconds: 0) from being created and force-deleted in a tight loop: a force-delete
        // does not count towards the restart back-off.
        var deadline = Later(deletion, policy.Timeout);
        if (target.Metadata.CreationTimestamp is { } created)
        {
            deadline = Max(deadline, Later(created, policy.Timeout));
        }

        // The loss as the taint manager counts it: from the taint (never before the loss itself),
        // or from when the pod was bound, for a pod created on the node after it was lost.
        var lostAt = evicting > since ? evicting : since;
        if (target.Metadata.CreationTimestamp is { } bound && bound > lostAt)
        {
            lostAt = bound;
        }

        if (evicted)
        {
            // Kubernetes has evicted the pod, so there is no toleration left to wait out: the
            // timeout runs from the loss (or the current taint) itself. For a normal eviction this
            // changes nothing (the eviction came a toleration later still). It matters for a pod
            // evicted before the loss that stands now: evicted under not-ready while its kubelet
            // still reported, or evicted, then evictions paused and the taint was removed, then
            // the node tainted again (a fresh timeAdded), when the old deletion deadline passed
            // long ago. The toleration is deliberately left out: with it, a toleration written as
            // a huge number would hold an evicted pod forever, while the same toleration written
            // without a limit would not.
            deadline = Max(deadline, Later(lostAt, policy.Timeout));
        }
        else
        {
            // A pod deleted without an eviction waits as an eviction would: the taint manager evicts
            // once the toleration has run out after the loss. The sums saturate: a toleration just
            // under the unlimited horizon must push the deadline out, never throw and stall the
            // reconcile.
            deadline = Max(deadline, Later(Later(lostAt, UnreachableToleration(target)), policy.Timeout));
        }

        // A pod already being deleted (by the garbage collector, a spec change, by hand) that the
        // taint manager marked later still counts as evicted, but its deletionTimestamp is the
        // earlier delete's: the timeout also runs from the eviction itself, so it normally comes
        // after Kubernetes gave up on the pod rather than at that moment. (The eviction time is the
        // DisruptionTarget condition's lastTransitionTime, which Kubernetes keeps when the
        // condition was already True for another reason, such as a drain; only the floor at the
        // loss plus the timeout above holds then.)
        if (EvictedAt(target) is { } evictedAt)
        {
            deadline = Max(deadline, Later(evictedAt, policy.Timeout));
        }

        if (now >= deadline)
        {
            return Step(new ForceDeletePod(target, lost.NodeName, since));
        }

        var remaining = deadline - now;
        return Step(new Wait(WaitReason.NodeLostRecoveryPending, remaining < RequeueBlocked ? remaining : RequeueBlocked, deadline));
    }

    /// <summary>
    /// True when the pod tolerates node.kubernetes.io/unreachable (NoExecute) without a time
    /// limit, or with one of <see cref="UnlimitedTolerationSeconds"/> or more, so Kubernetes never
    /// evicts it from a lost node in practice. A key-less Exists toleration matches every taint;
    /// Equal (the default operator) matches only the taint's empty value.
    /// </summary>
    public static bool NeverEvictedWhenUnreachable(V1Pod pod)
    {
        // As the taint manager decides: a time limit on any matching toleration wins (the smallest
        // one applies); only when every matching toleration is unlimited does the pod stay forever.
        // A limit of a century or more counts as unlimited, so both spellings of "forever" get the
        // same honest status, and the deadline arithmetic never comes near DateTime.MaxValue.
        var matching = pod.Spec?.Tolerations?.Where(ToleratesUnreachable).ToList() ?? [];
        return matching.Count > 0 && matching.All(t => t.TolerationSeconds is not { } seconds || seconds >= UnlimitedTolerationSeconds);
    }

    /// <summary>A tolerationSeconds of this (100 years) or more counts as no time limit.</summary>
    public const long UnlimitedTolerationSeconds = 100L * 365 * 24 * 60 * 60;

    /// <summary>
    /// How long Kubernetes lets the pod stay on an unreachable node before evicting it: the smallest
    /// tolerationSeconds among the tolerations that match node.kubernetes.io/unreachable (NoExecute),
    /// or zero when none sets one (without a matching toleration the taint manager evicts at once).
    /// Tolerations without a time limit are <see cref="NeverEvictedWhenUnreachable"/>'s concern.
    /// </summary>
    public static TimeSpan UnreachableToleration(V1Pod pod)
    {
        var seconds = pod.Spec?.Tolerations?
            .Where(t => t.TolerationSeconds is not null && ToleratesUnreachable(t))
            .Select(t => Math.Max(t.TolerationSeconds!.Value, 0))
            .DefaultIfEmpty(0)
            .Min() ?? 0;

        // TimeSpan.FromSeconds throws above about 9.2e11 seconds; such a toleration means "never"
        // in practice, and the deadline arithmetic saturates on TimeSpan.MaxValue.
        return seconds >= MaxTolerationSeconds ? TimeSpan.MaxValue : TimeSpan.FromSeconds(seconds);
    }

    private static readonly long MaxTolerationSeconds = (long)TimeSpan.MaxValue.TotalSeconds;

    /// <summary><paramref name="at"/> plus <paramref name="delay"/>, saturating at <see cref="DateTime.MaxValue"/> instead of throwing.</summary>
    private static DateTime Later(DateTime at, TimeSpan delay) =>
        delay > DateTime.MaxValue - at ? DateTime.MaxValue : at + delay;

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>
    /// True when the toleration matches the node.kubernetes.io/unreachable NoExecute taint. A
    /// key-less Exists toleration matches every taint; Equal (the default operator) matches only
    /// the taint's empty value.
    /// </summary>
    private static bool ToleratesUnreachable(V1Toleration t) =>
        (string.IsNullOrEmpty(t.Effect) || t.Effect == "NoExecute")
        && (string.IsNullOrEmpty(t.Key)
            ? t.OperatorProperty == "Exists"
            : t.Key == UnreachableTaint
                && (t.OperatorProperty == "Exists" || (t.OperatorProperty is null or "" or "Equal" && string.IsNullOrEmpty(t.Value))));

    /// <summary>
    /// True when the taint manager deleted the pod (its DisruptionTarget condition), as opposed to
    /// a delete that came from anyone else.
    /// </summary>
    public static bool EvictedByTaintManager(V1Pod pod) =>
        pod.Status?.Conditions?.Any(c => c.Type == "DisruptionTarget" && c.Status == "True" && c.Reason == "DeletionByTaintManager") == true;

    /// <summary>
    /// Normally when the taint manager marked the pod for deletion: its DisruptionTarget condition's
    /// lastTransitionTime, or null when it was not evicted or the time is not set. Kubernetes keeps
    /// that time when the condition was already True for another reason (e.g. a drain's
    /// EvictionByEvictionAPI), so it can be earlier than the taint manager's mark.
    /// </summary>
    public static DateTime? EvictedAt(V1Pod pod) =>
        pod.Status?.Conditions?.FirstOrDefault(c => c.Type == "DisruptionTarget" && c.Status == "True" && c.Reason == "DeletionByTaintManager")?.LastTransitionTime;

    private const string UnreachableTaint = "node.kubernetes.io/unreachable";

    /// <summary>
    /// True when spec.suspend is true: the pod is deleted (gracefully) and none is created, while
    /// the Singleton and its claims are kept.
    /// </summary>
    public static bool IsSuspended(V1Singleton singleton) => singleton.Spec?.Suspend == true;

    /// <summary>
    /// How long the crash-loop back-off still holds a new pod back, or null when none is in force.
    /// A back-off belongs to the spec that kept failing (status.backoffTemplateHash): a changed spec
    /// is tried at once. The controller uses this too, to skip the pod list while the answer is going to be a back-off.
    /// </summary>
    public static TimeSpan? BackOffRemaining(V1Singleton singleton, DateTime now) =>
        singleton.Status is { BackoffUntil: { } until } status
            && until > now && PodBuilder.IsCurrentHash(singleton, status.BackoffTemplateHash)
            ? until - now
            : null;

    private static ReconcileAction? SuspendDelete(V1Singleton singleton, PodState pod) => pod switch
    {
        // Own pods only (PodForeign is never ours). A terminating pod just finishes going.
        PodRunning r => Step(new DeletePod(r.Pod, DeleteReason.Suspended)),
        PodDrifted d => Step(new DeletePod(d.Pod, DeleteReason.Suspended)),
        PodFailed f => Step(new DeletePod(f.Pod, DeleteReason.Suspended)),
        PodTerminating => NoStep,
        PodForeign => NoStep,
        NoPod => NoStep,
    };

    /// <summary>True when two storage entries resolve to the same claim name.</summary>
    public static bool HasDuplicateClaimNames(V1Singleton singleton)
    {
        var names = PodBuilder.Volumes(singleton).Select(v => PvcBuilder.ClaimName(singleton.Metadata.Name, v)).ToList();
        return names.Distinct(StringComparer.Ordinal).Count() != names.Count;
    }

    private static ReconcileAction? ReleaseStep(V1Singleton singleton, IReadOnlyList<V1PersistentVolumeClaim> unreferenced, IReadOnlyList<OwnershipRefusal> refused)
    {
        // A refused release is reported on the ClaimOwnership condition; the next claim is still tried.
        foreach (var claim in unreferenced)
        {
            if (NeedsRelease(singleton, claim) && !IsRefused(refused, claim))
            {
                return Step(new SetPvcOwnership(claim, Owned: false));
            }
        }

        return NoStep;
    }

    /// <summary>An unreferenced claim that still has this Singleton's owner reference.</summary>
    private static bool NeedsRelease(V1Singleton singleton, V1PersistentVolumeClaim claim) =>
        claim.Metadata.DeletionTimestamp is null
        && claim.Metadata.OwnerReferences?.Any(o => o.Uid == singleton.Metadata.Uid) == true;

    private static bool IsRefused(IReadOnlyList<OwnershipRefusal> refused, V1PersistentVolumeClaim claim) =>
        refused.Any(r => r.ClaimName == claim.Metadata.Name);

    /// <summary>
    /// The claims whose owner references do not match their entry's retainOnDelete (unreferenced
    /// claims: retained), or that still carry another
    /// Singleton's reference: the claims (referenced or not) a <see cref="SetPvcOwnership"/> is
    /// still due for. The ClaimOwnership condition is computed from this.
    /// </summary>
    public static IReadOnlyList<V1PersistentVolumeClaim> OwnershipOutOfStep(V1Singleton singleton, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim> unreferenced)
    {
        var due = new List<V1PersistentVolumeClaim>();
        foreach (var observed in claims)
        {
            var claim = observed.State switch
            {
                PvcPending p => p.Claim,
                PvcBound b => b.Claim,
                PvcMissing => null,
                PvcTerminating => null,
                PvcForeign => null,
            };
            if (claim is not null && NeedsOwnershipChange(singleton, observed.Volume, claim))
            {
                due.Add(claim);
            }
        }

        due.AddRange(unreferenced.Where(c => NeedsRelease(singleton, c)));
        return due;
    }

    /// <summary>True when <paramref name="claim"/> has another Singleton's owner reference.</summary>
    public static bool HasOtherSingletonOwner(V1Singleton singleton, V1PersistentVolumeClaim claim) =>
        claim.Metadata.OwnerReferences?.Any(o => OwnerReferences.IsOtherSingleton(o, singleton)) == true;

    /// <summary>The storage action that has to happen before anything else, if any.</summary>
    /// <remarks>
    /// Returns <c>Nullable&lt;ReconcileAction&gt;</c>. Never write <c>null</c> where a union is the
    /// target type: it converts to a union whose Value is null, not to "no action".
    /// Claims no storage entry refers to any more are only released (ReleaseStep), never mounted or adopted.
    /// </remarks>
    private static ReconcileAction? StorageStep(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<OwnershipRefusal> refused, bool suspended)
    {
        foreach (var observed in claims)
        {
            if (ClaimStep(singleton, pod, observed, refused, suspended) is { } step)
            {
                return step;
            }
        }

        return NoStep;
    }

    /// <remarks>
    /// While suspended no pod will mount the claims, so a missing claim is not created and nothing
    /// waits on a claim; existing claims still get their ownership (retention) kept in step.
    /// </remarks>
    private static ReconcileAction? ClaimStep(V1Singleton singleton, PodState pod, ObservedClaim observed, IReadOnlyList<OwnershipRefusal> refused, bool suspended) => observed.State switch
    {
        // A switch expression (not statement) keeps the compiler's exhaustiveness check.
        PvcMissing => suspended ? NoStep : Step(new CreatePvc(PvcBuilder.Build(singleton, observed.Volume))),
        PvcPending p => OwnershipStep(singleton, pod, observed.Volume, p.Claim, refused, suspended),
        PvcBound b => OwnershipStep(singleton, pod, observed.Volume, b.Claim, refused, suspended),
        // A terminating claim still mounted by the pod only finishes once that pod is gone (the
        // claim-protection finalizer), so Recreate must proceed; only creation waits.
        PvcTerminating => !suspended && pod.Value is NoPod ? Step(new Wait(WaitReason.PvcTerminating, RequeueTerminating)) : NoStep,
        // Never mount a claim we do not manage. A failed or terminating pod is still cleaned up,
        // but a working pod is never deleted for a spec change while no replacement can start.
        PvcForeign => !suspended && NeedsNewPodSoon(pod) ? Step(new Wait(WaitReason.NameConflict, RequeueBlocked)) : NoStep,
    };

    /// <summary>
    /// True when the pod rules would create a pod now, or delete a working pod to make room for one
    /// (Recreate). Both must wait while the claim belongs to someone else, so the old pod keeps running.
    /// </summary>
    private static bool NeedsNewPodSoon(PodState pod) => pod switch
    {
        NoPod => true,
        PodDrifted => true,
        PodTerminating => false,
        PodFailed => false,
        PodForeign => false,
        PodRunning => false,
    };

    // Nullable<ReconcileAction> with HasValue == false: "no storage step".
    private static ReconcileAction? NoStep => default;

    private static ReconcileAction? Step(ReconcileAction action) => action;

    /// <remarks>
    /// When the API server refused the change (<paramref name="refused"/>), what happens next
    /// depends on what the owner references protect. Which Singleton a claim belongs to is decided
    /// by its label (a claim labelled for another one is <see cref="PvcForeign"/> and never mounted);
    /// the owner references only decide what the garbage collector deletes. Each claim follows its
    /// own entry's retainOnDelete, so a refusal on one claim says nothing about another:
    /// <list type="bullet">
    /// <item>Our own reference missing with retainOnDelete: false: the claim would outlive the Singleton. Data is
    /// kept, the safe direction; the pod is managed as usual.</item>
    /// <item>Our own reference left with retainOnDelete: true: the claim would be deleted with the Singleton. The
    /// reference is there whether or not a pod runs, so holding the pod back would not protect the
    /// data, only turn a clean-up problem into an outage; the pod is managed as usual and the
    /// ClaimOwnership condition warns before anyone deletes the Singleton.</item>
    /// <item>Another Singleton's reference left (a hand-over): the garbage collector deletes a claim
    /// this one writes to once that Singleton is gone (usually it already is: an earlier Singleton
    /// of the same name). Fails closed: no new pod is started on it, and a working pod is not
    /// deleted for a spec change, until the reference is gone. A running pod is left alone, as
    /// with <see cref="PvcForeign"/>.</item>
    /// </list>
    /// </remarks>
    private static ReconcileAction? OwnershipStep(V1Singleton singleton, PodState pod, V1SingletonStorage volume, V1PersistentVolumeClaim claim, IReadOnlyList<OwnershipRefusal> refused, bool suspended)
    {
        if (!NeedsOwnershipChange(singleton, volume, claim))
        {
            return NoStep;
        }

        if (!IsRefused(refused, claim))
        {
            return Step(new SetPvcOwnership(claim, Owned: !PvcBuilder.RetainOnDelete(volume)));
        }

        return HasOtherSingletonOwner(singleton, claim) && !suspended && NeedsNewPodSoon(pod)
            ? Step(new Wait(WaitReason.ClaimOwnershipRejected, RequeueBlocked))
            : NoStep;
    }

    private static bool NeedsOwnershipChange(V1Singleton singleton, V1SingletonStorage volume, V1PersistentVolumeClaim claim)
    {
        // Owner reference present exactly when this entry's claim is to be deleted with the Singleton.
        var wantOwned = !PvcBuilder.RetainOnDelete(volume);
        var isOwned = claim.Metadata.OwnerReferences?.Any(o => o.Uid == singleton.Metadata.Uid) == true;
        // A claim handed over from another Singleton must not keep that Singleton's owner
        // reference, or deleting it would garbage-collect a claim this one mounts.
        return wantOwned != isOwned || HasOtherSingletonOwner(singleton, claim);
    }

    /// <summary>True when status already reflects the observation, ignoring timestamps.</summary>
    private static bool StatusMatches(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim>? unreferenced, IReadOnlyList<OwnershipRefusal> refused, NodeState node, DateTime now)
    {
        var current = singleton.Status;
        if (current is null)
        {
            return false;
        }

        var desired = StatusCalculator.Compute(singleton, pod, claims, new PodsListed([]), unreferenced, refused, new UpdateStatus(), now, node.Value as NodeForbidden);
        return StatusCalculator.Equivalent(current, desired);
    }

    /// <summary>
    /// True while the Singleton is being deleted with foreground propagation: the garbage collector
    /// deletes its pod first and keeps the Singleton until the pod is gone. Not with orphan
    /// propagation, where the pod is to be kept, nor with background propagation (the Singleton is
    /// gone at once and the garbage collector deletes the pod afterwards).
    /// </summary>
    public static bool IsForegroundDeleting(V1Singleton singleton) =>
        singleton.Metadata.DeletionTimestamp is not null
        && singleton.Metadata.Finalizers?.Contains(ForegroundDeletionFinalizer) == true
        && singleton.Metadata.Finalizers?.Contains(OrphanFinalizer) != true;

    private const string ForegroundDeletionFinalizer = "foregroundDeletion";
    private const string OrphanFinalizer = "orphan";

    /// <summary>
    /// True only when the pod is unambiguously the pod of an earlier Singleton with this Singleton's
    /// name and namespace, which no longer exists: it has the fixed name, the namespace, our label
    /// with this name, and exactly one Singleton owner reference, which is its controller, names
    /// this Singleton, and carries a UID other than this Singleton's. A Singleton's name is unique in
    /// its namespace, so that UID belongs to no live Singleton (the controller re-checks that against
    /// the API server before it acts). A pod without the owner reference (orphaned with
    /// --cascade=orphan, or never ours) or with any other shape is not one.
    /// </summary>
    public static bool IsPreviousIncarnation(V1ObjectMeta meta, V1Singleton singleton)
    {
        var (name, uid) = (singleton.Metadata.Name, singleton.Metadata.Uid);
        if (string.IsNullOrEmpty(uid) || meta.Name != name || meta.NamespaceProperty != singleton.Metadata.NamespaceProperty || !HasSingletonLabel(meta, singleton))
        {
            return false;
        }

        var singletonOwners = meta.OwnerReferences?
            .Where(o => o.Kind == SingletonConstants.Kind && o.ApiVersion?.StartsWith(SingletonConstants.Group + "/", StringComparison.Ordinal) == true)
            .ToList() ?? [];
        return singletonOwners is [{ Controller: true } owner]
            && owner.Name == name
            && !string.IsNullOrEmpty(owner.Uid)
            && owner.Uid != uid;
    }

    /// <summary>The UID of the earlier Singleton a <see cref="IsPreviousIncarnation"/> pod belongs to, or null.</summary>
    public static string? PreviousOwnerUid(V1ObjectMeta meta, V1Singleton singleton) =>
        IsPreviousIncarnation(meta, singleton) ? meta.OwnerReferences!.First(o => o.Controller == true).Uid : null;

    /// <summary>Ours: controlled by this Singleton's UID and labelled with its name.</summary>
    internal static bool IsOwnPod(V1ObjectMeta meta, V1Singleton singleton) =>
        IsControlledBy(meta, singleton) && HasSingletonLabel(meta, singleton);

    internal static bool HasSingletonLabel(V1ObjectMeta meta, V1Singleton singleton) =>
        meta.Labels?.TryGetValue(SingletonConstants.SingletonLabel, out var value) == true && value == singleton.Metadata.Name;

    internal static bool IsControlledBy(V1ObjectMeta meta, V1Singleton singleton) =>
        meta.OwnerReferences?.Any(o => o.Controller == true && o.Uid == singleton.Metadata.Uid) == true;
}
