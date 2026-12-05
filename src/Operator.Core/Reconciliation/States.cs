using k8s.Models;
using SingletonOperator.Core.Entities;

namespace SingletonOperator.Core.Reconciliation;

// ---- Observed pod -------------------------------------------------------------------------

/// <summary>No pod object with the Singleton's name exists.</summary>
public sealed record NoPod;

/// <summary>The pod object exists and has a deletionTimestamp. It may still be running.</summary>
public sealed record PodTerminating(V1Pod Pod);

/// <summary>The pod reached a terminal phase (Failed or Succeeded) and will never run again.</summary>
public sealed record PodFailed(V1Pod Pod);

/// <summary>The pod is live and its template hash matches the desired spec.</summary>
public sealed record PodRunning(V1Pod Pod);

/// <summary>The pod is live but was built from an outdated spec.</summary>
public sealed record PodDrifted(V1Pod Pod, string? ActualHash, string DesiredHash);

/// <summary>
/// A pod with the Singleton's name exists but is not controlled by this Singleton.
/// The operator never touches it; a human has to resolve the name clash.
/// </summary>
public sealed record PodForeign(V1Pod Pod);

public union PodState(NoPod, PodTerminating, PodFailed, PodRunning, PodDrifted, PodForeign);

// ---- Observed claim -----------------------------------------------------------------------

/// <summary>The claim for a volume claim entry does not exist.</summary>
public sealed record PvcMissing;

/// <summary>The claim exists but is not bound yet (normal with WaitForFirstConsumer).</summary>
public sealed record PvcPending(V1PersistentVolumeClaim Claim);

/// <summary>The claim exists and is bound.</summary>
public sealed record PvcBound(V1PersistentVolumeClaim Claim);

/// <summary>The claim is being deleted. A pod must not be started against it.</summary>
public sealed record PvcTerminating(V1PersistentVolumeClaim Claim);

/// <summary>
/// A claim with the expected name exists but was not created for this Singleton, or something other
/// than a Singleton owns it.
/// </summary>
public sealed record PvcForeign(V1PersistentVolumeClaim Claim);

public union PvcState(PvcMissing, PvcPending, PvcBound, PvcTerminating, PvcForeign);

/// <summary>A pod other than the Singleton's own that mounts one of its claims.</summary>
public sealed record ClaimUser(string ClaimName, string PodName);

/// <summary>One spec.volumeClaims entry and what was observed for its claim.</summary>
public sealed record ObservedClaim(V1SingletonVolumeClaim Volume, PvcState State);

// ---- Observed node ------------------------------------------------------------------------

/// <summary>The node was not looked at: no pod, not scheduled yet, or the pod is ready.</summary>
public sealed record NodeNotChecked;

/// <summary>The node reports status (Ready True or False): the kubelet is in charge of the pod.</summary>
public sealed record NodeReachable;

/// <summary>
/// The node stopped reporting (Ready=Unknown) at <paramref name="Since"/>, or the Node object is
/// gone (<paramref name="Since"/> null). Nothing can confirm whether the pod's containers stopped.
/// </summary>
public sealed record NodeLost(string NodeName, DateTime? Since);

public union NodeState(NodeNotChecked, NodeReachable, NodeLost);
