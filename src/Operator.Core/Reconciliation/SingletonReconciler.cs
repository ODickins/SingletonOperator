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

        var desired = PodBuilder.TemplateHash(singleton);
        var actual = pod.Metadata.Annotations?.TryGetValue(SingletonConstants.TemplateHashAnnotation, out var h) == true ? h : null;
        return actual == desired ? new PodRunning(pod) : new PodDrifted(pod, actual, desired);
    }

    /// <summary>Classify the claim of one volume claim entry.</summary>
    /// <param name="singleton">The owner.</param>
    /// <param name="volume">The volume claim entry.</param>
    /// <param name="claim">The claim named by <see cref="PvcBuilder.ClaimName"/>, or null when there is none.</param>
    public static ObservedClaim ObservePvc(V1Singleton singleton, V1SingletonVolumeClaim volume, V1PersistentVolumeClaim? claim) =>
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
            return new NodeLost(nodeName, null);
        }

        // Ready=Unknown: the node controller stopped hearing from the kubelet. Ready=False still
        // means a live kubelet that manages (and can stop) the pod's containers.
        var ready = node.Status?.Conditions?.FirstOrDefault(c => c.Type == "Ready");
        return ready?.Status == "Unknown" ? new NodeLost(nodeName, ready.LastTransitionTime) : new NodeReachable();
    }

    /// <summary>Decide the single next step.</summary>
    /// <param name="singleton">The Singleton as last read.</param>
    /// <param name="pod">Observed pod.</param>
    /// <param name="claims">Observed claims, one per spec.volumeClaims entry.</param>
    /// <param name="node">Observed node of the pod.</param>
    /// <param name="recovery">Operator-wide node-loss recovery defaults: a pod evicted from a lost node is force-deleted once its deletionTimestamp plus the timeout has passed.</param>
    /// <param name="now">Current time (UTC); the restart back-off and the node-loss deadline depend on it.</param>
    public static ReconcileAction Decide(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, NodeState node, NodeLossRecoveryPolicy recovery, DateTime now) =>
        Decide(singleton, pod, claims, [], node, recovery, now);

    /// <inheritdoc cref="Decide(V1Singleton, PodState, IReadOnlyList{ObservedClaim}, NodeState, NodeLossRecoveryPolicy, DateTime)"/>
    /// <param name="unreferenced">
    /// Claims labelled for this Singleton that no current volumeClaims entry refers to (an entry was
    /// removed or renamed, or its claimName changed). Only their owner reference is managed: they
    /// are released when whenDeleted is Retain, so Retain protects every claim of the Singleton.
    /// </param>
    public static ReconcileAction Decide(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim> unreferenced, NodeState node, NodeLossRecoveryPolicy recovery, DateTime now) =>
        Decide(singleton, pod, claims, unreferenced, [], node, recovery, now);

    /// <inheritdoc cref="Decide(V1Singleton, PodState, IReadOnlyList{ObservedClaim}, IReadOnlyList{V1PersistentVolumeClaim}, NodeState, NodeLossRecoveryPolicy, DateTime)"/>
    /// <param name="podsInNamespace">
    /// The pods in the Singleton's namespace, read only while there is no pod and the Singleton has
    /// claims. No pod is created while another one still uses a claim (see <see cref="ClaimUsers"/>).
    /// </param>
    public static ReconcileAction Decide(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1PersistentVolumeClaim> unreferenced, IReadOnlyList<V1Pod> podsInNamespace, NodeState node, NodeLossRecoveryPolicy recovery, DateTime now)
    {
        // The Singleton itself is going away: garbage collection owns cleanup from here.
        if (singleton.Metadata.DeletionTimestamp is not null)
        {
            return new Wait(WaitReason.SingletonDeleting, RequeueTerminating);
        }

        var next = NextStep(singleton, pod, claims, podsInNamespace, node, recovery, now);

        // Housekeeping, in every state: Retain must hold for claims the spec no longer refers to as
        // well. Only in place of a wait or a status update, so a refused release never holds up pod
        // creation or replacement.
        if (next.Value is Wait or UpdateStatus && ReleaseStep(singleton, unreferenced) is { } release)
        {
            return release;
        }

        return next;
    }

    private static ReconcileAction NextStep(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, IReadOnlyList<V1Pod> podsInNamespace, NodeState node, NodeLossRecoveryPolicy recovery, DateTime now)
    {
        // A pod on a lost node comes first: nothing else can make progress while it exists.
        if (NodeStep(singleton, pod, node, recovery.For(singleton), now) is { } nodeStep)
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
        if (StorageStep(singleton, pod, claims, suspended) is { } step)
        {
            return step;
        }

        return pod switch
        {
            // Suspended: no pod is created until spec.suspend is false or removed.
            NoPod when suspended => new Wait(WaitReason.Suspended, RequeueSteady),

            // Crash-loop back-off: a pod that keeps failing is not replaced in a tight loop.
            // A back-off belongs to the spec that kept failing: a changed spec is tried at once.
            // (No recorded hash: a status written before the hash existed; honour its back-off.)
            NoPod when singleton.Status is { BackoffUntil: { } until } status
                && until > now && (status.BackoffTemplateHash is null || status.BackoffTemplateHash == PodBuilder.TemplateHash(singleton))
                => new Wait(WaitReason.BackOff, until - now),

            // Two pods on one claim would corrupt its data, and ReadWriteOnce only stops that across
            // nodes. Another pod may still use the claim (e.g. a StatefulSet pod whose claim was just
            // labelled for takeover), so creation waits until it is gone.
            NoPod when ClaimUsers(singleton, podsInNamespace).Count > 0 => new Wait(WaitReason.ClaimInUse, RequeueBlocked),

            // Rule 6: build and create. Rule 2: fixed name, never generateName.
            NoPod => new CreatePod(PodBuilder.Build(singleton), IsRestart: singleton.Status?.PodName is not null),

            // Rule 3: the old object still exists (possibly on a lost node). Never create, never force.
            PodTerminating => new Wait(WaitReason.PodTerminating, RequeueTerminating),

            // Rule 4: terminal pods are deleted; the replacement comes on a later reconcile.
            PodFailed f => new DeletePod(f.Pod, DeleteReason.Terminated),

            // Rule 5: Recreate semantics. Delete first, create only once it is gone.
            PodDrifted d => new DeletePod(d.Pod, DeleteReason.SpecChanged),

            PodForeign => new Wait(WaitReason.NameConflict, RequeueBlocked),

            PodRunning => StatusMatches(singleton, pod, claims, now)
                ? new Wait(WaitReason.Steady, RequeueSteady)
                : new UpdateStatus(),
        };
    }

    /// <summary>
    /// What to do about our pod on a lost node, if anything. Without recovery: report and wait for a
    /// human (rule 3). With recovery: wait for Kubernetes to evict the pod (its
    /// node.kubernetes.io/unreachable toleration runs out), then for its deletion deadline
    /// (deletionTimestamp, which includes the grace period) plus the timeout, then force-delete it
    /// (UID-guarded) so the normal path recreates it on a healthy node. A pod deleted before the
    /// loss, rather than evicted, also waits until the loss plus its toleration plus the timeout.
    /// The timeout is a delay, not proof the containers stopped: a partitioned kubelet never sees
    /// the deletion.
    /// </summary>
    private static ReconcileAction? NodeStep(V1Singleton singleton, PodState pod, NodeState node, NodeLossRecoveryPolicy policy, DateTime now)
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
            PodTerminating t => IsOwnPod(t.Pod.Metadata, singleton) ? t.Pod : null,
            // A terminal pod is not running anywhere; the normal delete handles it.
            PodFailed => null,
            PodRunning r => r.Pod,
            PodDrifted d => d.Pod,
        };
        if (target is null || target.Spec?.NodeName != lost.NodeName)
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

        // deletionTimestamp comes from the API server's clock, now from ours; the timeout absorbs
        // the skew. The creation floor keeps a pod pinned to the lost node (tolerationSeconds: 0,
        // timeoutSeconds: 0) from being created and force-deleted in a tight loop: a force-delete
        // does not count towards the restart back-off.
        var deadline = deletion + policy.Timeout;
        if (target.Metadata.CreationTimestamp is { } created && created + policy.Timeout > deadline)
        {
            deadline = created + policy.Timeout;
        }

        if (!evicted && since + UnreachableToleration(target) + policy.Timeout > deadline)
        {
            deadline = since + UnreachableToleration(target) + policy.Timeout;
        }

        if (now >= deadline)
        {
            return Step(new ForceDeletePod(target, lost.NodeName, since));
        }

        var remaining = deadline - now;
        return Step(new Wait(WaitReason.NodeLostRecoveryPending, remaining < RequeueBlocked ? remaining : RequeueBlocked));
    }

    /// <summary>
    /// True when the pod tolerates node.kubernetes.io/unreachable (NoExecute) without a time
    /// limit, so Kubernetes never evicts it from a lost node. A key-less Exists toleration matches
    /// every taint; Equal (the default operator) matches only the taint's empty value.
    /// </summary>
    public static bool NeverEvictedWhenUnreachable(V1Pod pod)
    {
        // As the taint manager decides: a time limit on any matching toleration wins (the smallest
        // one applies); only when every matching toleration is unlimited does the pod stay forever.
        var matching = pod.Spec?.Tolerations?.Where(ToleratesUnreachable).ToList() ?? [];
        return matching.Count > 0 && matching.All(t => t.TolerationSeconds is null);
    }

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
        return TimeSpan.FromSeconds(seconds);
    }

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

    private const string UnreachableTaint = "node.kubernetes.io/unreachable";

    /// <summary>
    /// True when spec.suspend is true: the pod is deleted (gracefully) and none is created, while
    /// the Singleton and its claims are kept.
    /// </summary>
    public static bool IsSuspended(V1Singleton singleton) => singleton.Spec?.Suspend == true;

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

    /// <summary>True when two volume claims resolve to the same claim name.</summary>
    public static bool HasDuplicateClaimNames(V1Singleton singleton)
    {
        var names = PodBuilder.Volumes(singleton).Select(v => PvcBuilder.ClaimName(singleton.Metadata.Name, v)).ToList();
        return names.Distinct(StringComparer.Ordinal).Count() != names.Count;
    }

    private static ReconcileAction? ReleaseStep(V1Singleton singleton, IReadOnlyList<V1PersistentVolumeClaim> unreferenced)
    {
        if (!PvcBuilder.RetainOnDelete(singleton))
        {
            return NoStep;
        }

        foreach (var claim in unreferenced)
        {
            if (claim.Metadata.DeletionTimestamp is null
                && claim.Metadata.OwnerReferences?.Any(o => o.Uid == singleton.Metadata.Uid) == true)
            {
                return Step(new SetPvcOwnership(claim, Owned: false));
            }
        }

        return NoStep;
    }

    /// <summary>The storage action that has to happen before anything else, if any.</summary>
    /// <remarks>
    /// Returns <c>Nullable&lt;ReconcileAction&gt;</c>. Never write <c>null</c> where a union is the
    /// target type: it converts to a union whose Value is null, not to "no action".
    /// Claims no volumeClaims entry refers to any more are only released (ReleaseStep), never mounted or adopted.
    /// </remarks>
    private static ReconcileAction? StorageStep(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, bool suspended)
    {
        foreach (var observed in claims)
        {
            if (ClaimStep(singleton, pod, observed, suspended) is { } step)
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
    private static ReconcileAction? ClaimStep(V1Singleton singleton, PodState pod, ObservedClaim observed, bool suspended) => observed.State switch
    {
        // A switch expression (not statement) keeps the compiler's exhaustiveness check.
        PvcMissing => suspended ? NoStep : Step(new CreatePvc(PvcBuilder.Build(singleton, observed.Volume))),
        PvcPending p => OwnershipStep(singleton, p.Claim),
        PvcBound b => OwnershipStep(singleton, b.Claim),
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

    private static ReconcileAction? OwnershipStep(V1Singleton singleton, V1PersistentVolumeClaim claim)
    {
        var wantOwned = !PvcBuilder.RetainOnDelete(singleton);
        var isOwned = claim.Metadata.OwnerReferences?.Any(o => o.Uid == singleton.Metadata.Uid) == true;
        // A claim handed over from another Singleton must not keep that Singleton's owner
        // reference, or deleting it would garbage-collect a claim this one mounts.
        var otherOwner = claim.Metadata.OwnerReferences?.Any(o => OwnerReferences.IsOtherSingleton(o, singleton)) == true;
        return wantOwned == isOwned && !otherOwner ? NoStep : Step(new SetPvcOwnership(claim, wantOwned));
    }

    /// <summary>True when status already reflects the observation, ignoring timestamps.</summary>
    private static bool StatusMatches(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, DateTime now)
    {
        var current = singleton.Status;
        if (current is null)
        {
            return false;
        }

        var desired = StatusCalculator.Compute(singleton, pod, claims, new UpdateStatus(), now);
        return StatusCalculator.Equivalent(current, desired);
    }

    /// <summary>Ours: controlled by this Singleton's UID and labelled with its name.</summary>
    internal static bool IsOwnPod(V1ObjectMeta meta, V1Singleton singleton) =>
        IsControlledBy(meta, singleton) && HasSingletonLabel(meta, singleton);

    internal static bool HasSingletonLabel(V1ObjectMeta meta, V1Singleton singleton) =>
        meta.Labels?.TryGetValue(SingletonConstants.SingletonLabel, out var value) == true && value == singleton.Metadata.Name;

    internal static bool IsControlledBy(V1ObjectMeta meta, V1Singleton singleton) =>
        meta.OwnerReferences?.Any(o => o.Controller == true && o.Uid == singleton.Metadata.Uid) == true;
}
