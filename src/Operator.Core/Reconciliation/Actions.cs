using k8s.Models;

namespace SingletonOperator.Core.Reconciliation;

/// <summary>Create the storage claim.</summary>
public sealed record CreatePvc(V1PersistentVolumeClaim Claim);

/// <summary>
/// Make the claim's owner reference match its storage entry's retainOnDelete (owned exactly when false).
/// <paramref name="Owned"/> true adds the owner reference, false removes it.
/// </summary>
public sealed record SetPvcOwnership(V1PersistentVolumeClaim Claim, bool Owned);

/// <summary>Create the pod. <paramref name="IsRestart"/> is true when it replaces an earlier pod.</summary>
public sealed record CreatePod(V1Pod Pod, bool IsRestart);

public enum DeleteReason
{
    /// <summary>The pod reached phase Failed or Succeeded.</summary>
    Terminated,

    /// <summary>The pod was built from an outdated spec (Recreate).</summary>
    SpecChanged,

    /// <summary>spec.suspend is true: the workload is stopped, not replaced.</summary>
    Suspended,
}

/// <summary>Delete the pod, guarded by its UID so a newer pod is never hit.</summary>
public sealed record DeletePod(V1Pod Pod, DeleteReason Reason);

/// <summary>
/// Delete the pod with grace period 0 and a UID precondition, because its node is lost and the
/// Singleton opted into node-loss recovery. The replacement is created on a later reconcile.
/// </summary>
public sealed record ForceDeletePod(V1Pod Pod, string NodeName, DateTime LostSince);

public enum WaitReason
{
    PodTerminating,
    PvcTerminating,
    NameConflict,
    SingletonDeleting,
    Steady,

    /// <summary>The pod keeps failing; the replacement waits for status.backoffUntil.</summary>
    BackOff,

    /// <summary>The pod's node is lost and node-loss recovery is off: a human has to act.</summary>
    NodeLost,

    /// <summary>The pod's node is lost and recovery is on; waiting for Kubernetes to evict the pod.</summary>
    NodeLostAwaitingEviction,

    /// <summary>The pod's node is lost, but the pod tolerates node.kubernetes.io/unreachable indefinitely (or for 100 years or more): it is never evicted, so never recovered.</summary>
    NodeLostNeverEvicted,

    /// <summary>
    /// The pod's node is lost and the pod is deleted (evicted, or deleted without an eviction), but the
    /// node does not carry the node.kubernetes.io/unreachable NoExecute taint: Kubernetes has not
    /// tainted it yet, or has paused evictions. Nothing is force-deleted until the taint is back.
    /// </summary>
    NodeLostNotEvicting,

    /// <summary>
    /// The pod was evicted from (or deleted without an eviction on) a lost node; it is force-deleted once
    /// its deletion deadline plus the recovery timeout passes, and no earlier than the loss plus the
    /// timeout (for a pod that was not evicted, the loss plus its unreachable toleration plus the
    /// timeout; for an evicted one, also its eviction plus the timeout). <see cref="Wait.Until"/> holds the time.
    /// </summary>
    NodeLostRecoveryPending,

    /// <summary>
    /// A terminating pod with the Singleton's name that is not its own (and not unambiguously left by
    /// an earlier Singleton of the same name) is on a lost node. The operator never force-deletes a
    /// pod it does not own, so a human has to act; nothing starts until the pod is gone.
    /// </summary>
    NodeLostForeignPod,

    /// <summary>Two storage entries resolve to the same claim name; nothing is created until the spec is fixed.</summary>
    DuplicateClaimName,

    /// <summary>Another pod still mounts one of the claims; the pod is created once nothing else uses it.</summary>
    ClaimInUse,

    /// <summary>
    /// The Singleton has claims, but the pods in its namespace could not be listed, so nothing
    /// confirms that no other pod mounts one of them; the pod is created once they can be listed.
    /// </summary>
    ClaimUsersUnknown,

    /// <summary>spec.suspend is true and there is no pod: nothing runs until it is resumed.</summary>
    Suspended,

    /// <summary>
    /// The API server refused to remove another Singleton's owner reference from a claim, so the
    /// garbage collector deletes the claim once that Singleton is gone: no new pod is started on it (and a working
    /// pod is not deleted for a spec change) until the reference is gone.
    /// </summary>
    ClaimOwnershipRejected,
}

/// <summary>
/// The API server refused (HTTP 400, 403 or 422) a <see cref="SetPvcOwnership"/> patch on the claim
/// named <paramref name="ClaimName"/> during this reconcile. Decide is asked again with it, so a
/// refused owner-reference change, which only matters for garbage collection, does not stop the
/// pod from being managed (see SingletonReconciler.OwnershipStep for the one case that does).
/// </summary>
public sealed record OwnershipRefusal(string ClaimName, int StatusCode, string Message);

/// <summary>Nothing to change; look again later.</summary>
/// <param name="Until">When the wait is for a known time (the force delete of <see cref="WaitReason.NodeLostRecoveryPending"/>), that time, for the status message; it can be further off than <paramref name="RequeueAfter"/>.</param>
public sealed record Wait(WaitReason Reason, TimeSpan RequeueAfter, DateTime? Until = null);

/// <summary>The world is as desired; only the status sub-resource is stale.</summary>
public sealed record UpdateStatus;

public union ReconcileAction(CreatePvc, SetPvcOwnership, CreatePod, DeletePod, ForceDeletePod, Wait, UpdateStatus);
