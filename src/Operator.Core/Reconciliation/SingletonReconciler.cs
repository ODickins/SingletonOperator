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

    /// <summary>Classify the claim of one storage entry.</summary>
    /// <param name="singleton">The owner.</param>
    /// <param name="volume">The storage entry.</param>
    /// <param name="claim">The claim named <c>&lt;name&gt;-&lt;volume name&gt;</c>, or null when there is none.</param>
    public static ObservedClaim ObservePvc(V1Singleton singleton, V1SingletonVolume volume, V1PersistentVolumeClaim? claim) =>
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

        // A claim we created always carries our label. Owner references alone cannot tell,
        // because a retained claim deliberately has none.
        if (claim.Metadata.Labels?.TryGetValue(SingletonConstants.SingletonLabel, out var owner) != true
            || owner != singleton.Metadata.Name)
        {
            return new PvcForeign(claim);
        }

        return claim.Status?.Phase == "Bound" ? new PvcBound(claim) : new PvcPending(claim);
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
    /// <param name="claims">Observed claims, one per spec.storage entry.</param>
    /// <param name="node">Observed node of the pod.</param>
    /// <param name="recovery">Operator-wide node-loss recovery defaults.</param>
    /// <param name="now">Current time (UTC); the restart back-off and node-loss timeout depend on it.</param>
    public static ReconcileAction Decide(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims, NodeState node, NodeLossRecoveryPolicy recovery, DateTime now)
    {
        // The Singleton itself is going away: garbage collection owns cleanup from here.
        if (singleton.Metadata.DeletionTimestamp is not null)
        {
            return new Wait(WaitReason.SingletonDeleting, RequeueTerminating);
        }

        // A pod on a lost node comes first: nothing else can make progress while it exists.
        if (NodeStep(singleton, pod, node, recovery.For(singleton), now) is { } nodeStep)
        {
            return nodeStep;
        }

        // Storage first (rule 1): a claim must exist before the pod that mounts it.
        if (StorageStep(singleton, pod, claims) is { } step)
        {
            return step;
        }

        return pod switch
        {
            // Crash-loop back-off: a pod that keeps failing is not replaced in a tight loop.
            // A back-off belongs to the spec that kept failing: a changed spec is tried at once.
            // (No recorded hash: a status written before the hash existed; honour its back-off.)
            NoPod when singleton.Status is { BackoffUntil: { } until } status
                && until > now && (status.BackoffTemplateHash is null || status.BackoffTemplateHash == PodBuilder.TemplateHash(singleton))
                => new Wait(WaitReason.BackOff, until - now),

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
    /// human (rule 3). With recovery: wait out the timeout, then force-delete the pod (UID-guarded) so
    /// the normal path recreates it on a healthy node.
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

        // The timeout runs from the later of the loss and the pod's creation: a pod bound to the
        // node after it was lost (e.g. a template that pins spec.nodeName) still gets the full
        // timeout, so a pinned pod is not created and force-deleted in a tight loop.
        var created = target.Metadata.CreationTimestamp;
        var from = created is { } c && c > since ? c : since;
        var lostFor = now - from;
        if (lostFor >= policy.Timeout)
        {
            return Step(new ForceDeletePod(target, lost.NodeName, since));
        }

        var remaining = policy.Timeout - lostFor;
        return Step(new Wait(WaitReason.NodeLostRecoveryPending, remaining < RequeueBlocked ? remaining : RequeueBlocked));
    }

    /// <summary>The storage action that has to happen before anything else, if any.</summary>
    /// <remarks>
    /// Returns <c>Nullable&lt;ReconcileAction&gt;</c>. Never write <c>null</c> where a union is the
    /// target type: it converts to a union whose Value is null, not to "no action".
    /// Claims of entries removed from spec.storage are not observed: they are not ours to manage now.
    /// </remarks>
    private static ReconcileAction? StorageStep(V1Singleton singleton, PodState pod, IReadOnlyList<ObservedClaim> claims)
    {
        foreach (var observed in claims)
        {
            if (ClaimStep(singleton, pod, observed) is { } step)
            {
                return step;
            }
        }

        return NoStep;
    }

    private static ReconcileAction? ClaimStep(V1Singleton singleton, PodState pod, ObservedClaim observed) => observed.State switch
    {
        // A switch expression (not statement) keeps the compiler's exhaustiveness check.
        PvcMissing => Step(new CreatePvc(PvcBuilder.Build(singleton, observed.Volume))),
        PvcPending p => OwnershipStep(singleton, observed.Volume, p.Claim),
        PvcBound b => OwnershipStep(singleton, observed.Volume, b.Claim),
        // A terminating claim still mounted by the pod only finishes once that pod is gone (the
        // claim-protection finalizer), so Recreate must proceed; only creation waits.
        PvcTerminating => pod.Value is NoPod ? Step(new Wait(WaitReason.PvcTerminating, RequeueTerminating)) : NoStep,
        // Never mount a claim we do not manage. A failed or terminating pod is still cleaned up,
        // but a working pod is never deleted for a spec change while no replacement can start.
        PvcForeign => NeedsNewPodSoon(pod) ? Step(new Wait(WaitReason.NameConflict, RequeueBlocked)) : NoStep,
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

    private static ReconcileAction? OwnershipStep(V1Singleton singleton, V1SingletonVolume volume, V1PersistentVolumeClaim claim)
    {
        var wantOwned = !volume.RetainOnDelete;
        var isOwned = claim.Metadata.OwnerReferences?.Any(o => o.Uid == singleton.Metadata.Uid) == true;
        return wantOwned == isOwned ? NoStep : Step(new SetPvcOwnership(claim, wantOwned));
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
