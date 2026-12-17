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

/// <summary>The claim for a storage entry does not exist.</summary>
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

/// <summary>One spec.storage entry and what was observed for its claim.</summary>
public sealed record ObservedClaim(V1SingletonStorage Volume, PvcState State);

// ---- Observed pods in the namespace -------------------------------------------------------

/// <summary>
/// The pods in the Singleton's namespace that matter to the claim check, from a complete read of
/// the namespace's pods. The controller does not keep the whole namespace: it pages through the
/// list, keeps only pods that mount one of the claims, and stops at the first page that has one.
/// So an empty list means every pod was seen and none uses a claim; a non-empty one names at
/// least one user (not necessarily all of them).
/// </summary>
public sealed record PodsListed(IReadOnlyList<V1Pod> Pods);

/// <summary>
/// The pods in the namespace were needed but could not be listed (timeout, throttling, 5xx, or a
/// role without pods/list). Nothing can confirm that no other pod mounts one of the claims.
/// </summary>
/// <param name="Error">Why the list failed, for the Ready condition (e.g. "HTTP 403: pods is forbidden ...").</param>
/// <param name="Forbidden">The API server refused the list (HTTP 403): a lasting cause, reported with a warning event.</param>
public sealed record PodsUnknown(string Error, bool Forbidden = false);

/// <summary>
/// The pods were not listed because no decision needed them (there is a pod, the Singleton has no
/// claims, or it is suspended). Not the same as "none": if a decision does depend on them, the
/// reconciler treats this like <see cref="PodsUnknown"/> and does not create the pod.
/// </summary>
public sealed record PodsNotRead;

public union PodsObservation(PodsListed, PodsUnknown, PodsNotRead);

// ---- Observed node ------------------------------------------------------------------------

/// <summary>The node was not looked at: no pod, not scheduled yet, or the pod is ready.</summary>
public sealed record NodeNotChecked;

/// <summary>The node reports status (Ready True or False): the kubelet is in charge of the pod.</summary>
public sealed record NodeReachable;

/// <summary>
/// The node stopped reporting (Ready=Unknown) at <paramref name="Since"/>, or the Node object is
/// gone (<paramref name="Since"/> null). Nothing can confirm whether the pod's containers stopped.
/// <paramref name="EvictingSince"/> is when the node got the node.kubernetes.io/unreachable
/// NoExecute taint, the taint Kubernetes' taint manager evicts pods on; null while the node does
/// not carry it. Without it Kubernetes is not evicting from this node: it has not tainted the node
/// yet, or it has paused evictions (a large or total zone outage: the node lifecycle controller
/// then holds new taints back, and in a total outage removes the ones it had set).
/// </summary>
public sealed record NodeLost(string NodeName, DateTime? Since, DateTime? EvictingSince);

/// <summary>
/// The operator may not read the pod's node (HTTP 403, e.g. a custom role without the cluster-scoped
/// nodes/get), and node-loss recovery is on for the Singleton. NodeStep treats it exactly as
/// <see cref="NodeNotChecked"/> (nothing is ever force-deleted on a node that could not be read);
/// it exists so the status says that recovery cannot work, and so it only changes whether the
/// status matches (UpdateStatus rather than Wait(Steady) for a pod that is not ready). <paramref name="Error"/> is the API
/// server's refusal.
/// </summary>
public sealed record NodeForbidden(string NodeName, string Error);

public union NodeState(NodeNotChecked, NodeReachable, NodeLost, NodeForbidden);
