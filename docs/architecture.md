# Architecture

← Back to the [README](../README.md)

This page explains how the Singleton operator is put together, for anyone who wants to change it.

## Overview

The operator is a .NET 11 application built on [KubeOps](https://github.com/buehler/dotnet-operator-sdk). It ships as a Native AOT binary in a chiseled (distroless) Ubuntu image and is installed with a Helm chart.

The code is split into two projects:

- **`Operator.Core`**: the `Singleton` types and all of the decision logic. It has no I/O and no clock (the time is passed in), so every decision can be unit-tested without a cluster.
- **`Operator`**: the host. It reads the cluster, asks `Operator.Core` what to do, carries out that one action, and writes status, events and metrics.

```text
          watch Singletons            watch labelled Pods / PVCs
                 │                               │
                 ▼                               ▼
        ┌─────────────────────┐ requeue ┌──────────────────────┐
        │ SingletonController │◄────────┤ OwnedResourceWatcher │
        └────────┬────────────┘         └──────────────────────┘
                 │ 1. observe: Singleton, pod, claims, node (and other pods)
                 ▼
        ┌──────────────────────────────┐
        │ SingletonReconciler.Decide   │  (Operator.Core, pure)
        └────────┬─────────────────────┘
                 │ 2. one ReconcileAction
                 ▼
        execute the action → compute status → write status, event, metrics → requeue
```

## Repository layout

| Path | Contents |
|---|---|
| `src/Operator.Core/Entities/V1Singleton.cs` | The CRD as C# types: spec, status and validation attributes. |
| `src/Operator.Core/SingletonConstants.cs` | API group, label and annotation names, phases and condition types. |
| `src/Operator.Core/Reconciliation/` | The pure core: observed states, actions, the decision, pod and claim building, and the status calculation. |
| `src/Operator/Controllers/SingletonController.cs` | The reconcile loop: observe, decide, execute, report. |
| `src/Operator/Watchers/OwnedResourceWatcher.cs` | Watches the operator's own Pods and PVCs and requeues their Singleton. |
| `src/Operator/Hosting/` | Probe and metrics HTTP server, Prometheus metrics, reconcile-loop liveness, the foreground-deletion sweep, leader-election failure reporting. |
| `src/Operator/Program.cs` | Host setup: KubeOps, leader election, watchers, probes. |
| `build/CrdGen/` | Generates the CRD and the operator's ClusterRole rules from the C# types. |
| `build/*.ps1` | Image build, CRD generation, chart lint. |
| `charts/singleton-operator/` | The Helm chart, including admission policies and user roles. |
| `tests/Operator.Core.Tests/` | Unit tests of the pure core. |
| `tests/Operator.Tests/` | Unit tests of the I/O layer (controller, watcher, liveness, metrics) against a fake API server. |
| `test/e2e.ps1` | End-to-end tests on kind. |

## The reconcile loop

Each reconcile of a Singleton goes through four steps.

### 1. Observe

`SingletonController` reads the current state and classifies it into closed sets of cases (C# unions, in `States.cs`):

- **Pod:** the pod with the Singleton's name, as one of `NoPod`, `PodRunning`, `PodDrifted` (built from an older spec), `PodFailed` (finished), `PodTerminating` or `PodForeign` (not ours).
- **Claims:** one per `storage` entry, as one of `PvcMissing`, `PvcPending`, `PvcBound`, `PvcTerminating` or `PvcForeign`.
- **Node:** the pod's node, as one of `NodeNotChecked`, `NodeReachable`, `NodeLost` or `NodeForbidden`. The node is only read when the pod is not ready, so the common case costs no extra request. A failed read is `NodeNotChecked` (logged), except a 403 for a Singleton with node-loss recovery on, which is `NodeForbidden`: `NodeStep` treats it exactly as `NodeNotChecked`, so no action changes; only the status does, and with it whether a not-ready `PodRunning` gets `UpdateStatus` or `Wait(Steady)` (see [Node-loss recovery](#node-loss-recovery)).
- **Other pods:** only when there is no pod and the Singleton has claims (and is not suspended), the pods in the namespace, to find any other pod that still mounts one of its claims. Observed as one of `PodsListed`, `PodsUnknown` (the list failed) or `PodsNotRead` (not needed).
- **Unreferenced claims:** the claims labelled for the Singleton that no `storage` entry refers to any more (not read while the Singleton is being deleted).

The node and unreferenced-claims reads are best effort: if one fails, it is logged and the reconcile goes on without it. The pod list is not, because it guards a safety rule: if it fails, the failure is logged and observed as `PodsUnknown`, and no pod is created until the list can be read (see Storage). It is read only when its answer can matter: there is no pod, the Singleton has claims, is not suspended and is not in a crash-loop back-off. It is paged (250 pods a page, all pages from one snapshot of the namespace) with a server-side `status.phase` selector that drops only finished pods, which the check ignores anyway; volumes cannot be selected server side, so each page is filtered in the operator and only pods that mount one of the claims are kept. Paging stops at the first page that has such a pod, so a large namespace costs one page of memory, not the whole list. Only a read of every page counts as "no other users": a failure on any page fails the whole list, and a continue token that expires between pages (HTTP 410) restarts the list from the first page once, then fails it.

The pod and claim reads are required: nothing is decided without them. If one is refused with `403 Forbidden` (a custom or trimmed role missing `pods/get` or `persistentvolumeclaims/get`), the reconcile stops before deciding, so nothing is created or deleted. The Singleton reports `Ready=False`, reason `Forbidden`, phase `Failed`, with a message naming the refused request (for example `get pods kuma in namespace apps`) and the API server's message. A `Forbidden` warning event is recorded when that message first appears. The status write is skipped when nothing changed, so a retry with the same refusal changes nothing. The reconcile retries every 30 seconds, and once the permission is granted the next pass observes normally and replaces the condition. The other status fields (restart count, back-off, last node and IP) are kept, and the pod, if any, is left as it is: it may still be running, but its state is not tracked until the read succeeds, so the node and IP shown are the last ones observed. The message says so. If the status write is refused too, that is logged and the retry still happens. The status then never records the refusal, so each retry publishes the event again; KubeOps folds events with the same reason and message into one Event and raises its count.

Any other failure of these reads (5xx, 429, timeouts, network errors) is treated as a passing API hiccup: it is logged and retried after 30 seconds without touching the status. A `401 Unauthorized` is treated the same way. It means the operator's own token was refused, so a status write would be refused too, and the client picks up a renewed token by itself.

A pod or claim counts as **ours** only if it carries the `odickins.github.io/singleton` label with the Singleton's name. A pod must also have a controller owner reference with the Singleton's UID. A claim with an owner reference to anything other than a Singleton is never ours (`PvcForeign`), because deleting that owner would delete the claim.

### 2. Decide

`SingletonReconciler.Decide` takes the observation and returns exactly **one** `ReconcileAction`:

| Action | When |
|---|---|
| `CreatePvc` | A claim is missing. Claims come before the pod that mounts them. |
| `SetPvcOwnership` | A claim's owner reference does not match its `storage` entry's `retainOnDelete` (owned exactly when it is `false`), or it still has another Singleton's reference. Also an unreferenced claim that still has our owner reference (unreferenced claims are always kept), but only in place of a `Wait` or `UpdateStatus`, so it never holds up the pod. If the API server refuses it, see [Refused owner-reference changes](#refused-owner-reference-changes). |
| `CreatePod` | There is no pod, no back-off is in force, and no other pod is known to use one of the claims (the pod list was read). |
| `DeletePod` | The pod has finished, was built from an older spec (Recreate), or the Singleton is suspended (`spec.suspend: true`). |
| `ForceDeletePod` | Node-loss recovery (opt-in): the pod was deleted on an unreachable node and its deadline has passed. See [Node-loss recovery](#node-loss-recovery). |
| `Wait` | Nothing to do now: a terminating pod, a suspended Singleton with no pod, a back-off, a name clash, a claim another pod still uses, claims whose users cannot be known because the pod list failed, or steady state. Each `Wait` has a reason and a requeue delay. |
| `UpdateStatus` | The cluster is as desired; only the status is stale. |

The order matters: a pod on a lost node is handled first (node-loss rules), then a suspended Singleton's pod is deleted (before any claim check, so no claim problem can keep it running), then claims, then the pod rules. While suspended no claim or pod is created.

Every `switch` over these unions is exhaustive with no default case. Adding a new state or action is a compile error until every decision handles it.

### 3. Execute

The controller carries out the action:

- Deletes carry a **UID precondition**, so they never hit a newer pod with the same name.
- A `409 Conflict` or `404 Not Found` means the world changed under us. The controller does nothing more and observes again on the next pass.
- A `422`, `403` or `400` means the API server refused the request (for example an invalid pod template). It is reported as `Ready=False`, reason `Rejected`, with a `Rejected` event. A refused `SetPvcOwnership` is the exception, described next.

#### Refused owner-reference changes

A claim's owner references decide only what the garbage collector deletes with the Singleton. Which Singleton a claim belongs to is decided by its label: a claim labelled for another Singleton is `PvcForeign` and is never mounted. So when the API server refuses a `SetPvcOwnership` patch with `422`, `403` or `400` (for example an admission policy that forbids editing claim owner references, or a role without `persistentvolumeclaims/patch` or `singletons/finalizers` on a cluster that enforces owner-reference permissions), the controller does not stop there. It records the refusal and asks `Decide` again with that claim's ownership change skipped, then carries out that action instead. The observation is still valid, because the refused patch changed nothing. Each claim can be skipped once per reconcile, so this always ends, and the patch is tried again on every reconcile, so fixing the policy or role heals it without anyone acting.

What the skipped change leaves behind, and what happens to the pod. Each claim follows its own entry, so a refusal on one claim does not change what happens to the others:

- **Our owner reference missing with `retainOnDelete: false`:** the claim would outlive the Singleton. The data is kept, which is the safe direction, so the pod is created and replaced as usual.
- **Our owner reference left with `retainOnDelete: true`** (or on an unreferenced claim): the claim would be deleted with the Singleton. The reference is there whether a pod runs or not, so holding the pod back would not protect the data, only turn a clean-up problem into an outage. The pod is managed as usual, and the condition tells whoever deletes the Singleton to remove the reference first.
- **Another Singleton's owner reference left** (a claim taken over from it): the garbage collector deletes a claim this one writes to once that Singleton is gone. Usually it already is (an earlier Singleton of the same name), so the claim can go at any moment. This fails closed. `Decide` returns `Wait` with reason `ClaimOwnershipRejected` instead of creating a pod, or deleting a working one for a spec change, so the Singleton reports phase `Failed` with `Ready=False`, reason `Rejected`. A running pod is left alone, as with `PvcForeign`. A failed pod is still cleaned up, and a suspended Singleton still stops its pod.

The refusal is reported on the `ClaimOwnership` condition (`False`, reason `Rejected`, naming the claim, what the refusal leaves behind, and the API server's message). Phase and `Ready` keep following the pod. A `ClaimOwnershipRejected` warning event is recorded when the message first appears or changes, and the leader counts the Singleton in the `singleton_claim_ownership_rejected` gauge, the signal to alert on, since the phase does not change. A reconcile that does not get as far as the patch (for example because a lost node is handled first) keeps the last `Rejected` message rather than switching to `Updating`, so the condition does not flap and the event is not repeated. So does a reconcile whose unreferenced-claims list failed, or that did not list them because the Singleton is being deleted: those claims are unknown, not absent, so they are not reported in step (the gauge does not drop either). If there is no last condition yet (a new Singleton), it is `Unknown` with reason `ClaimsNotListed`, not `InSync`, which would flip to `Rejected`, with its event, on the next good pass. A request refused later in the same reconcile (for example the pod create) still reports the ownership refusal on `ClaimOwnership`. The release of an unreferenced claim does not replace the `ClaimOwnershipRejected` wait, so that wait's phase does not flap either.

### 4. Report

`StatusCalculator.Compute` works out the new status from the observation and the action that was carried out: the phase, the conditions, the restart count and the back-off. It is also pure. The controller writes the status only when it has changed, records an event, updates the metrics and requeues:

| Situation | Requeue after |
|---|---|
| Something just changed | 2s |
| A pod or claim is terminating | 5s |
| Blocked (name clash, claim in use, pod list failed, lost node, a required read refused or failed), or the Singleton is being deleted (only the foreground-deletion sweep reconciles it) | 30s |
| Steady, or suspended with no pod | 5 minutes |
| Back-off | until `status.backoffUntil` |

The status write is built so that the restart count and the crash-loop back-off survive an API server under pressure, and are never counted twice:

- **Counts are keyed by pod UID.** `status.podUID` is the UID of the latest pod `restartCount` accounts for, and `status.lastFailedPodUID` the last failed pod counted in `consecutiveFailures`. A created replacement is counted only if the status does not already name its UID, and a failed pod only if it is not already the last one counted. So recomputing a status from a copy that already carries the increment changes nothing.
- **Conflicts.** A `409` re-reads the Singleton and recomputes the status from the fresh copy, up to three writes.
- **Transient failures.** A `5xx`, `429`, timeout or network error is retried after 250 ms, 500 ms and 1 s, by resending the same object with the same resourceVersion. If the failed attempt did reach the API server (a timeout after the commit), the resend gets a `409` and the recompute from the stored copy is a no-op, thanks to the UID keys. The re-read after a `409` is retried from the same three retries. The whole write, attempts and waits included, has a 10 second budget (`StatusWriteBudget`): an attempt still waiting for the API server when it runs out is cancelled, and no retry starts that would end after it, so an API server that accepts connections but does not answer costs one write 10 seconds, not several times the HTTP client's 100 second timeout. Cancellation (shutdown, lost leadership) ends the waits at once. Once the retries are used up, the error goes to the catch-all and the reconcile is retried after 30 seconds. A refusal (`403`, `422`, ...) is not retried.
- **A failure is recorded before the failed pod is deleted.** The failed pod is the only evidence of the failure, and it is gone once deleted, so for `DeletePod` of a terminated pod the status (with the failure counted) is written first. If the delete then fails, or succeeds without the answer arriving, the next reconcile neither loses the failure nor counts it again. If that status write fails transiently, the pod is kept, since deleting it would lose the failure, but only while the back-off this failure earns has not run out, counted from when the pod ended (its last container exit, by the kubelet's timestamps) and from when the operator first held it (by its own clock, so a node clock running ahead cannot stretch the hold), whichever runs out first. Keeping a dead pod is itself a back-off: once it has lasted as long as the one it stands in for, holding it longer protects nothing and only keeps the Singleton down. So the hold is at most 5 minutes (the back-off cap), and none for a first failure or after a pod that ran long enough to reset the streak. The start time is kept in memory (`FailureHolds`), so a restarted operator or a new leader can add at most one more back-off; it is dropped when the Singleton is deleted or stops deleting that pod (the pod is gone, replaced or the Singleton suspended). While it holds, the reconcile is retried every 30 seconds or when the hold ends, if sooner, and a `FailureNotRecorded` Warning event is published once per pod (the events API usually still works when status writes do not). When the hold ends, the pod is deleted anyway, with a second `FailureNotRecorded` event, and only the back-off is lost. The start time is kept until the pod is seen gone, so a delete that fails is retried at once on the next pass, without a new hold or another event; a status write that keeps conflicting keeps it too. If the write is refused, which retrying will not fix (for example a role without `singletons/status` update), the pod is deleted at once, with the same event, so the Singleton is not left down for good. If the Singleton is gone or recreated, or the status write keeps conflicting, nothing is deleted and the next pass observes again.
- **A lost restart is counted later.** If the status write after a replacement pod was created is lost anyway, the next reconcile finds our pod with a UID the status does not name, and counts the restart then, with `lastRestartTime` set to the pod's creation time. A status without `podUID` (the first pod, after a suspend, or after a create whose response named no UID) adopts the pod without counting it. Two replacements in a row whose writes were both lost count as one. The `singleton_pod_restarts_total` metric is counted in memory when the pod is created, so it does not depend on the status write.

## Building the pod

`PodBuilder` turns a Singleton into the desired pod and claims. Like the rest of the core, it is pure:

- The pod is named after the Singleton and labelled `odickins.github.io/singleton=<name>`. It gets a controller owner reference to the Singleton, and `restartPolicy` is forced to `Always`.
- For each `storage` entry, it adds a pod volume of the entry's name that refers to the claim (replacing a template volume of that name), and mounts it at `mountPath` in every container and init container: a `volumeMounts` entry, or for `volumeMode: Block` a `volumeDevices` entry with `devicePath` set to `mountPath`. In each container, a template mount of the entry's own volume at that path (`volumeMounts` for Filesystem, `volumeDevices` for Block) is kept as written, with its `subPath`, `readOnly` and the like, in place of the injected one; any other `volumeMounts` or `volumeDevices` entry at the same path is replaced (trailing slashes ignored); template mounts of the volume at other paths are kept. A kept mount is in `spec.template`, so it counts for the template hash.
- The claim is named `<singleton>-<name>`, or `claimName` if that is set. It gets an owner reference to the Singleton only when the entry sets `retainOnDelete: false`.

### Detecting spec changes

The pod carries an `odickins.github.io/template-hash` annotation. The hash covers only what the user writes that reaches the pod: `spec.template`, plus each `storage` entry's name, claim name, `mountPath` and `volumeMode` (unset counts as `Filesystem`), sorted by name: everything the injected volume and mount are made from, so changing any of them recreates the pod.

- The input is canonicalised (keys sorted, nulls dropped), so reordering fields changes nothing.
- Values the CRD defaults (`ports[].protocol: TCP` and `imagePullSecrets[].name: ""`, the server-side apply keys upstream defaults) are dropped when they equal the default. The API server fills them in on every Singleton it serves, so a defaulted value and an omitted one must hash the same: the hash then depends only on the pod, and a CRD change that defaults another key leaves every pod's hash as it was once that key is added to `PodBuilder.CrdDefaults`. A pod is current when its annotation equals this hash; the crash-loop back-off compares its recorded hash the same way.
- Claim-only settings (size, class, access modes, labels, annotations, `retainOnDelete`) are left out, because they cannot change the pod.
- How the operator injects is left out too. Upgrading the operator never restarts existing pods; changes to what it injects reach a pod the next time it is recreated.

A pod whose annotation does not match the desired hash is `PodDrifted`, which leads to `DeletePod` and then `CreatePod` (Recreate).

## Watching

KubeOps watches `Singleton` objects. `OwnedResourceWatcher<T>` also watches Pods and PVCs that carry the `odickins.github.io/singleton` label, and requeues their Singleton. A deleted or failed pod is noticed straight away instead of at the next resync.

KubeOps never reconciles a Singleton once it has a `deletionTimestamp`: its finalizer path takes over, and it does nothing for Kubernetes' own `foregroundDeletion` finalizer. A Singleton deleted with foreground propagation stays until the garbage collector has removed its pod, and a pod on a lost node is never removed by itself, so `ForegroundDeletionRecovery` (leader only) reconciles each Singleton under foreground deletion (not orphan, not background) through `SingletonController.ReconcileDeletingAsync` every 30 seconds, or sooner when a recovery deadline is nearer. It finds them two ways. The garbage collector deletes the pod right after it marks the Singleton, and `OwnedResourceWatcher` hands the Singleton of every pod or claim event to `ForegroundDeletionRecovery.Notify`, which wakes the loop when it is under foreground deletion and not already known; that pass reads only the newly reported Singletons again (fresh, by GET) and reconciles them, and later events for a known one change nothing. As a backstop (a missed watch event, a standby that just became leader), it lists all Singletons every 2 minutes, in pages of 200 (`limit`/`continue`). A list with a failed page counts as failed: the known Singletons are kept and read again, and the list is retried on the next pass. Between lists it only reads the known Singletons again. Every reconcile runs on the service's own loop, one at a time; a report only wakes it. That reconcile is the normal one, so for a deleting Singleton `Decide` only ever returns a node-loss step for its own pod or `Wait(SingletonDeleting)` (see [Node-loss recovery](#node-loss-recovery)). It does not beat the reconcile heartbeat, which is about the KubeOps queue.

A reconnect resumes from the last resourceVersion it saw, so a routine watch timeout does not replay everything. When that resourceVersion has expired, the API server answers with 410 Gone, either as the HTTP response or as an `ERROR` event on the stream (which KubernetesClient throws as a `KubernetesException`). Both are routine: the watcher logs them at Debug and reconnects without a resourceVersion, which replays every labelled object. Any other failure is logged as a Warning and also reconnects with a full replay. Every reconnect waits 5 seconds first.

## Storage

- Claims are created before the pod and are never edited afterwards. Differences between the `storage` entry and the claim are reported on the `StorageBound` condition (`ClaimSpecDiffers`).
- `retainOnDelete: false` on an entry gives its claim an owner reference to the Singleton, so the garbage collector deletes it with the Singleton. `true` (the default) removes that owner reference. Claims that no current `storage` entry refers to any more are always released (the entry that may have asked for deletion is gone), whatever state the pod is in.
- An existing claim can be taken over by setting `claimName` and labelling the claim `odickins.github.io/singleton=<singleton>`. A claim with an owner reference to anything but a Singleton (for example a StatefulSet that was not deleted with `--cascade=orphan`) is refused with `ClaimOwnedElsewhere`; the operator does not remove that reference itself. A reference to another Singleton is removed when the claim is adopted.
- Two pods must never write to one claim. The claims admission policy stops a claim's label moving straight from one Singleton to another, and before it creates a pod the operator checks that no other pod (running or terminating) mounts one of its claims; until then it waits with `ClaimInUse`. The check fails closed: if the pods cannot be listed (a timeout, throttling, an API server error, or a role without `pods/list`), the operator waits with `ClaimUsersUnknown` and retries every 30 seconds instead of creating the pod. The Ready condition carries the error, so a lasting cause such as a missing permission is visible on the Singleton; a refused list (403) also records a `Forbidden` warning event when Ready changes to `ClaimUsersUnknown` for it or its message changes. The phase is not `Failed`. A Singleton without claims, a suspended one, one in a crash-loop back-off and one whose pod exists do not depend on the list.

## Node-loss recovery

`NodeStep` in `SingletonReconciler` runs before everything else. It acts on our own pod on the node that `ObserveNode` reported as `NodeLost`, and on a terminating pod an earlier Singleton of the same name left there (see below):

| Situation | Decision |
|---|---|
| Recovery off | `Wait(NodeLost)`: report and wait for a human. |
| Node object deleted | `Wait(PodTerminating)`: Kubernetes' pod garbage collector removes the pod. |
| Pod not evicted yet, all its tolerations matching `node.kubernetes.io/unreachable` have no limit (or one of 100 years or more, `UnlimitedTolerationSeconds`) | `Wait(NodeLostNeverEvicted)`: it will never be evicted, so it is never recovered. The message lists the manual ways out. |
| Pod not evicted yet | `Wait(NodeLostAwaitingEviction)`. A drifted pod waits too: deleting it ourselves would skip Kubernetes' eviction wait. |
| Pod already force-deleted (grace period 0), waiting for finalizers | `Wait(PodTerminating)`: another force delete would change nothing. |
| Pod deleted without an eviction, all its tolerations matching `node.kubernetes.io/unreachable` have no limit (or one of 100 years or more) | `Wait(NodeLostNeverEvicted)`. An evicted pod is not held here, however it tolerates the taint: Kubernetes has already evicted it. |
| Pod deleted (evicted or not), node without the `node.kubernetes.io/unreachable:NoExecute` taint | `Wait(NodeLostNotEvicting)`: Kubernetes has not tainted the node yet, or has paused evictions. |
| Pod deleted (evicted or not), before the deadline | `Wait(NodeLostRecoveryPending)` until the deadline, which the wait carries (`Until`) for the status message. |
| Pod deleted, past the deadline | `ForceDeletePod`: grace period 0, UID precondition. |

A pod counts as evicted when it has the `DisruptionTarget` condition with reason `DeletionByTaintManager`. The deadline of every deleted pod is the latest of these, each plus the timeout:

- `deletionTimestamp`;
- `creationTimestamp`. This stops a pod pinned to the lost node from being created and force-deleted in a tight loop, because a force delete does not count towards the restart back-off;
- the loss as the taint manager counts it: the latest of the loss, the taint's `timeAdded` and the pod's `creationTimestamp` (the taint manager counts from when the pod appeared on the tainted node). This subsumes the `creationTimestamp` term;
- for a pod that was not evicted, the time an eviction from this loss was due: that same time plus its `node.kubernetes.io/unreachable` toleration (`UnreachableToleration`: the smallest matching `tolerationSeconds`, 0 when none matches);
- for an evicted pod, the `DisruptionTarget` condition's `lastTransitionTime` (`EvictedAt`): normally when the taint manager marked it. Kubernetes keeps that time when the condition was already `True` for another reason (for example a drain's `EvictionByEvictionAPI` just before the loss), so it can be earlier; only the loss term above holds then.

An evicted pod has no toleration term: Kubernetes has already given up on it, so there is no toleration left to wait out. With one, a toleration written as a huge number would hold an evicted pod forever while the same toleration written without a limit (which `UnreachableToleration` skips) would not. Without it, both are recovered the same way.

For an ordinary eviction the first one decides: the eviction came when the toleration ran out after the taint, and its `deletionTimestamp` adds the grace period. The others only ever make the deadline later, for pods whose `deletionTimestamp` says nothing about this loss:

- a pod deleted before its node was lost (by a spec change, a suspend, by hand), whose containers may still be running there: it waits as long as an eviction would have made it;
- a pod evicted before the taint that stands now (evicted, then evictions paused and the taint removed, then the node tainted again with a fresh `timeAdded`), or evicted under `not-ready` while its kubelet still reported, before the node went silent: its old deletion deadline has long passed, and it waits the timeout after the current loss;
- a pod already being deleted (by the garbage collector, a spec change, by hand) that the taint manager marks when its toleration runs out: it counts as evicted, but its `deletionTimestamp` is the earlier delete's, so the timeout runs from the eviction itself.

The eviction pause. A pod that is not deleted yet is never touched: it waits for the taint manager, which only evicts from a node with the `node.kubernetes.io/unreachable:NoExecute` taint. The node lifecycle controller decides per zone, with its default flags. A zone in partial disruption (at least 55% of its nodes not ready, and more than 2 of them) gets no new taints if it has at most 50 nodes; in a larger zone tainting only slows down. A zone with no ready node is tainted at the normal rate while other zones are healthy. Only when every zone has no ready node does it stop tainting altogether, and then it also removes the taints it had set. `ObserveNode` records the taint and its `timeAdded` as `NodeLost.EvictingSince`, and no deleted pod is force-deleted while it is missing. That covers a pod deleted without an eviction, which has no eviction of its own to wait for, and a pod evicted just before the pause, which Kubernetes has since stopped acting on. The check is the same signal the taint manager uses, read from the same Node object, so the operator never acts while Kubernetes holds back. A taint without `timeAdded` (the node lifecycle controller always sets it) counts from the loss.

The `node.kubernetes.io/out-of-service` taint (non-graceful node shutdown) is not looked at: with it, Kubernetes force-deletes the pod and force-detaches its volumes itself, and the Singleton sees `NoPod` and recreates it. If the operator's own force delete races Kubernetes', the loser gets 404 or a UID-precondition 409, both handled as "already changed".

**A pod left by an earlier Singleton of the same name.** A Singleton deleted with background propagation (the `kubectl` default) while its node was lost is gone at once; the garbage collector deletes its pod, which then stays `Terminating` on the lost node. A new Singleton with the same name cannot create its pod while that one holds the name. `IsPreviousIncarnation` recognises the old pod only when it is unambiguous: the fixed name and namespace, the `odickins.github.io/singleton` label with this name, and exactly one Singleton owner reference, which is its controller, names this Singleton and has another UID. Because a Singleton's name is unique in its namespace, that UID belongs to no live Singleton. Such a pod, once terminating, goes through `NodeStep` exactly as our own would, under this Singleton's `nodeLossRecovery` (the earlier Singleton's settings are gone with it) and the same eviction-taint, toleration and deadline gates. Before the force delete the controller lists the Singletons in the namespace and checks that this Singleton is the live one of its name (same UID, not deleting) and that none has the pod's owner UID, so a decision taken from an out-of-date copy never removes a pod a live Singleton owns; otherwise it logs, deletes nothing and looks again in 30 seconds. The pods admission policy stops anyone but the operator from creating a pod with the label or a Singleton owner reference, so such a pod is one the operator made. A pod that is not yet terminating is still a `NameConflict` (the garbage collector deletes it soon).

**Any other terminating pod with the name** on the lost node (no Singleton owner reference, for example orphaned with `--cascade=orphan`, or any other shape) is never touched: `Wait(NodeLostForeignPod)`, reported as `Ready=False`, reason `NodeLost`, saying a human has to remove it. While the Singleton is suspended nothing would start anyway, so the reason is `Suspended`, and the message says the pod will still hold the name once it is resumed. With the Node object deleted it is the ordinary `PodTerminating` wait (the pod garbage collector removes it).

**A deleting Singleton.** With background propagation the Singleton is gone at once, and with orphan propagation (`orphan` finalizer) the pod is to be kept, so neither is touched: `Wait(SingletonDeleting)`. With foreground propagation (`foregroundDeletion` finalizer and no `orphan`), the garbage collector deletes our pod and keeps the Singleton until the pod is gone, which on a lost node is never. Deleting that pod is what the user asked for, so `NodeStep` still runs for our own pod (never for an earlier Singleton's or anyone else's), with the same opt-in and gates; nothing else happens (no create, no claim change). The garbage collector has usually deleted the pod before the taint manager marks it (which it still does when the toleration runs out), so the deadline is the latest of its `deletionTimestamp`, the loss and that eviction, each plus the timeout (before the eviction it takes the deleted-without-eviction deadline, toleration included). The `ForegroundDeletionRecovery` sweep is what reconciles such a Singleton (see [Watching](#watching)).

**A node that cannot be read.** Recovery depends on reading the pod's node (cluster-scoped `nodes/get`). When that read is refused with 403 and the Singleton has recovery on, `ObserveNodeAsync` returns `NodeForbidden` with the API server's text. `NodeStep` ignores it like `NodeNotChecked`, so nothing is ever force-deleted on a node that could not be read and no other decision changes. `StatusCalculator` reports `Ready=False`, reason `NodeForbidden`, while our pod is terminating or running but not ready (the states the node is read for) and no earlier reason (a lost node, a suspend, a claim problem, a back-off) explains it, and the controller publishes a `Forbidden` warning event whenever Ready changes to that reason or its message changes. Nothing remembers the refusal across a ready spell (a ready pod's node is not read), so a pod that keeps losing readiness gets the event each time; KubeOps counts repeats of the same message on one event. With recovery off the node is only extra information, so a refusal is just logged.

Settings come from `spec.nodeLossRecovery`, falling back field by field to the operator defaults (`NodeLossRecoveryPolicy.FromEnvironment`, set by the Helm values `nodeLossRecovery.*`).

## Admission policies

The chart installs three `ValidatingAdmissionPolicy` objects (Kubernetes 1.30 or later). They back up what the operator cannot enforce by itself:

- **Singleton spec:** `restartPolicy` must be `Always` or unset, the name is at most 63 characters, storage sizes must be positive, claim names must be unique, and a `storage` entry's name must not clash with a template volume. The operator also refuses duplicate claim names itself, because the policy is optional.
- **Pods:** apart from the operator's own service account, nobody may add, change or remove the Singleton label or owner reference, or the template hash, and nobody may edit a Singleton pod's containers in place, including an in-place resize through `pods/resize`. `kubectl debug` (ephemeral containers) still works.
- **Claims:** nobody may change a claim's `odickins.github.io/singleton` label from one Singleton to another in one step. Adding the label (a takeover) and removing it stay allowed.

## High availability and health

- The chart runs two replicas, spread across nodes, with a PodDisruptionBudget. KubeOps leader election (a Lease named `<fullname>-leader` in the operator's namespace, the chart's `OPERATOR_NAME` plus `-leader`) ensures that only one replica reconciles. The operator's Role can create Leases there but read and renew only that one, so it cannot take over another workload's Lease. KubeOps' elector reports almost none of its failures (a refused create or renew and an unanswered request are silent), and a replica that is not leading makes no other API call, so the operator replaces KubeOps' elector factory with one that builds the same elector over a wrapped Lease lock (`LeaderElectionDiagnostics`). Every failed Lease request (refused, unanswered within the renew deadline, or unable to connect) is counted in `singleton_leader_election_errors_total` and logged as a `Leader election: <request> failed: <error>` warning, at most once a minute with the number of failures in between; losing a race to another replica (409) is not a failure. A replica refused its Lease or cut off from the API server therefore says so instead of logging nothing. That Lease only covers one release, so the chart supports one install per cluster and makes a second install fail: its cluster-scoped objects have fixed names, and `helm install` refuses to run when another release's objects exist (see [one install per cluster](install.md#one-install-per-cluster)).
- `ProbeServer` serves `/healthz`, `/readyz` and `/metrics` on port 8080 with `HttpListener`. Leaving out ASP.NET keeps the AOT binary small.
- `/healthz` fails if the leader has Singletons to manage but has not reconciled any for too long (`ReconcileLivenessMonitor`). The kubelet then restarts it, and the standby takes over.
- `/readyz` is ready once the host has started, including on the standby, so the PodDisruptionBudget counts both replicas.
- Only the leader reports `singleton_phase` and `singleton_claim_ownership_rejected`. Standbys report zero, so values are not double-counted. A replica forgets everything it counted when its elector stops leading (and again at any scrape while it is not leading), so one that loses and regains leadership between two scrapes does not keep counting Singletons deleted meanwhile. A status write that finds the Singleton gone (404, or gone or replaced on the re-read after a 409) drops its entries too.

## Generated files

The CRD (`charts/singleton-operator/templates/crd-singletons.yaml`) and the operator's ClusterRole rules (`charts/singleton-operator/files/clusterrole-rules.yaml`) are generated by `build/CrdGen` from `V1Singleton` and the controller's `[EntityRbac]` attributes. Never edit them by hand: run `./build/generate-crds.ps1`. CI runs it with `-Check` and fails on any drift.

The pod template part of the CRD comes from the KubernetesClient models, so the package version decides which pod fields a Singleton accepts, and bumping it is a CRD change. Those models carry no server-side apply markers; `build/CrdGen/PodSchemaMarkers.cs` adds the `x-kubernetes-list-type`, `x-kubernetes-list-map-keys` and `x-kubernetes-map-type` markers that the upstream Kubernetes OpenAPI document has for the same types, plus the `required` or `default` each list-map key needs. Every list in the template must have an entry there: when a KubernetesClient bump brings a new list, the generator fails and names it, and the entry is copied from the upstream OpenAPI for that Kubernetes version. The generator also checks the whole CRD schema against the structural-schema rules the API server enforces (`build/CrdGen/StructuralSchema.cs`: list and map types, list-map keys, nullable items, junctors) and refuses to write one that breaks them; a unit test runs the same checks on the committed chart. If the bump adds a default anywhere in the template (a defaulted list-map key, say), the template hash must drop it too (`PodBuilder.CrdDefaults`), or the upgrade restarts pods; a unit test fails until it does.

## Testing

- **Unit tests** (`tests/Operator.Core.Tests`) cover the pure core: decisions, back-off, status, pod building, storage, node loss and validation. The clock is a parameter, so the tests are deterministic.
- **I/O unit tests** (`tests/Operator.Tests`) cover the code that talks to the API server, with an in-memory `IKubernetesClient` (calls through `ApiClient` go to a real KubernetesClient over a fake HTTP handler) and injected API errors: how each HTTP status of each action maps to an outcome, the status write's conflict and transient-failure retries (including a write that landed although it timed out, and a lost restart counted on the next reconcile), the failure recorded before a failed pod is deleted (and the failed pod held no longer than its back-off while that cannot be done), the status write's 10 second budget, the reconcile catch-all, refused (403) pod and claim reads reported as `Forbidden`, a refused node read reported as `NodeForbidden` (once, and only with recovery on) without any delete, the fail-closed pod list and its paging (a claim user on a later page, a failure part-way, an expired continue token), the watch's resume and its full replay after an expired resourceVersion (a 410 response, or the `KubernetesException` KubernetesClient throws for a watch `ERROR` event) or any other failure, the liveness monitor, and leader gating, including losing and regaining the Lease (with real `LeaderElector`s over an in-memory lock). Two tests pin the operator's RBAC to what KubeOps really does: its event publisher only gets, creates and replaces core/v1 Events, and its elector only gets, creates and replaces the one Lease named after `OPERATOR_NAME` (`build/lint-chart.ps1` checks that the chart's Role names the same Lease). The same real elector shows that a refused Lease read or create, an unreachable API server and an unanswered request are each logged once (and a lost creation race not at all). Time comes from a test clock, so nothing sleeps, except the Lease tests, which run the real elector for a fraction of a second.
- **End-to-end tests** (`test/e2e.ps1`) build the image, install the chart on a kind cluster, and check the guarantees against a real API server.
