using k8s.Models;

namespace SingletonOperator.Core.Reconciliation;

/// <summary>Create the storage claim.</summary>
public sealed record CreatePvc(V1PersistentVolumeClaim Claim);

/// <summary>
/// Make the claim's owner reference match spec.persistentVolumeClaimRetentionPolicy.whenDeleted.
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

    /// <summary>The pod's node is lost, but the pod tolerates node.kubernetes.io/unreachable indefinitely: it is never evicted, so never recovered.</summary>
    NodeLostNeverEvicted,

    /// <summary>The pod was evicted from a lost node; it is force-deleted once its deletion deadline plus the recovery timeout passes.</summary>
    NodeLostRecoveryPending,

    /// <summary>Two claim templates resolve to the same claim name; nothing is created until the spec is fixed.</summary>
    DuplicateClaimName,
}

/// <summary>Nothing to change; look again later.</summary>
public sealed record Wait(WaitReason Reason, TimeSpan RequeueAfter);

/// <summary>The world is as desired; only the status sub-resource is stale.</summary>
public sealed record UpdateStatus;

public union ReconcileAction(CreatePvc, SetPvcOwnership, CreatePod, DeletePod, ForceDeletePod, Wait, UpdateStatus);
