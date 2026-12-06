# Architecture

← Back to the [README](../README.md)

This page explains how the Singleton operator is put together, for anyone who wants to change it.

## Overview

The operator is a .NET 11 application built on [KubeOps](https://github.com/buehler/dotnet-operator-sdk). It ships as a Native AOT binary in a distroless image and is installed with a Helm chart.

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
| `src/Operator/Hosting/` | Probe and metrics HTTP server, Prometheus metrics, reconcile-loop liveness. |
| `src/Operator/Program.cs` | Host setup: KubeOps, leader election, watchers, probes. |
| `build/CrdGen/` | Generates the CRD and the operator's ClusterRole rules from the C# types. |
| `build/*.ps1` | Image build, CRD generation, chart lint. |
| `charts/singleton-operator/` | The Helm chart, including admission policies and user roles. |
| `tests/Operator.Core.Tests/` | Unit tests of the pure core. |
| `test/e2e.ps1` | End-to-end tests on kind. |

## The reconcile loop

Each reconcile of a Singleton goes through four steps.

### 1. Observe

`SingletonController` reads the current state and classifies it into closed sets of cases (C# unions, in `States.cs`):

- **Pod:** the pod with the Singleton's name, as one of `NoPod`, `PodRunning`, `PodDrifted` (built from an older spec), `PodFailed` (finished), `PodTerminating` or `PodForeign` (not ours).
- **Claims:** one per `volumeClaims` entry, as one of `PvcMissing`, `PvcPending`, `PvcBound`, `PvcTerminating` or `PvcForeign`.
- **Node:** the pod's node, as one of `NodeNotChecked`, `NodeReachable` or `NodeLost`. The node is only read when the pod is not ready, so the common case costs no extra request.
- **Other pods:** only when there is no pod and the Singleton has claims, the pods in the namespace, to find any other pod that still mounts one of its claims.
- **Unreferenced claims:** only under `whenDeleted: Retain`, the claims labelled for the Singleton that no `volumeClaims` entry refers to any more.

The last three reads are best effort: if one fails, it is logged and the reconcile goes on without it.

A pod or claim counts as **ours** only if it carries the `odickins.github.io/singleton` label with the Singleton's name. A pod must also have a controller owner reference with the Singleton's UID. A claim with an owner reference to anything other than a Singleton is never ours (`PvcForeign`), because deleting that owner would delete the claim.

### 2. Decide

`SingletonReconciler.Decide` takes the observation and returns exactly **one** `ReconcileAction`:

| Action | When |
|---|---|
| `CreatePvc` | A claim is missing. Claims come before the pod that mounts them. |
| `SetPvcOwnership` | A claim's owner reference does not match `persistentVolumeClaimRetentionPolicy`. Under `Retain`, also an unreferenced claim that still has our owner reference, but only in place of a `Wait` or `UpdateStatus`, so it never holds up the pod. |
| `CreatePod` | There is no pod, no back-off is in force, and no other pod uses one of the claims. |
| `DeletePod` | The pod has finished, was built from an older spec (Recreate), or the Singleton is suspended (`spec.suspend: true`). |
| `ForceDeletePod` | Node-loss recovery (opt-in): the pod was deleted on an unreachable node and its deadline has passed. See [Node-loss recovery](#node-loss-recovery). |
| `Wait` | Nothing to do now: a terminating pod, a suspended Singleton with no pod, a back-off, a name clash, a claim another pod still uses, or steady state. Each `Wait` has a reason and a requeue delay. |
| `UpdateStatus` | The cluster is as desired; only the status is stale. |

The order matters: a pod on a lost node is handled first (node-loss rules), then a suspended Singleton's pod is deleted (before any claim check, so no claim problem can keep it running), then claims, then the pod rules. While suspended no claim or pod is created.

Every `switch` over these unions is exhaustive with no default case. Adding a new state or action is a compile error until every decision handles it.

### 3. Execute

The controller carries out the action:

- Deletes carry a **UID precondition**, so they never hit a newer pod with the same name.
- A `409 Conflict` or `404 Not Found` means the world changed under us. The controller does nothing more and observes again on the next pass.
- A `422`, `403` or `400` means the API server refused the request (for example an invalid pod template). It is reported as `Ready=False`, reason `Rejected`, with a `Rejected` event.

### 4. Report

`StatusCalculator.Compute` works out the new status from the observation and the action that was carried out: the phase, the conditions, the restart count and the back-off. It is also pure. The controller writes the status only when it has changed, records an event, updates the metrics and requeues:

| Situation | Requeue after |
|---|---|
| Something just changed | 2s |
| A pod or claim is terminating | 5s |
| Blocked (name clash, claim in use, lost node) | 30s |
| Steady, or suspended with no pod | 5 minutes |
| Back-off | until `status.backoffUntil` |

## Building the pod

`PodBuilder` turns a Singleton into the desired pod and claims. Like the rest of the core, it is pure:

- The pod is named after the Singleton and labelled `odickins.github.io/singleton=<name>`. It gets a controller owner reference to the Singleton, and `restartPolicy` is forced to `Always`.
- For each `volumeClaims` entry, it adds a pod volume of the same name that refers to the claim, as a StatefulSet does. Mounting it is left to the template's `volumeMounts`.
- The claim is named `<singleton>-<metadata.name>`, or `claimName` if that is set.

### Detecting spec changes

The pod carries an `odickins.github.io/template-hash` annotation. The hash covers only what the user writes that reaches the pod: `spec.template`, plus each `volumeClaims` entry's name and claim name. (The hash input still uses the key `volumeClaimTemplates`, the field's old name: renaming it would restart every pod with claims.)

- The input is canonicalised (keys sorted, nulls dropped), so reordering fields changes nothing.
- Claim-only settings (size, class, retention policy) are left out, because they cannot change the pod.
- What the operator injects is left out too. Upgrading the operator never restarts existing pods; changes to what it injects reach a pod the next time it is recreated. The one exception is a Singleton still using the removed `spec.storage`: its translation adds `volumeClaims` entries and `volumeMounts` to the hashed input, so its pod is recreated once on upgrade.

A pod whose annotation does not match the desired hash is `PodDrifted`, which leads to `DeletePod` and then `CreatePod` (Recreate).

## Watching

KubeOps watches `Singleton` objects. `OwnedResourceWatcher<T>` also watches Pods and PVCs that carry the `odickins.github.io/singleton` label, and requeues their Singleton. A deleted or failed pod is noticed straight away instead of at the next resync.

## Storage

- Claims are created before the pod and are never edited afterwards. Differences between the `volumeClaims` entry and the claim are reported on the `StorageBound` condition (`ClaimSpecDiffers`).
- `whenDeleted: Delete` gives the claim an owner reference to the Singleton, so the garbage collector deletes it with the Singleton. `Retain` (the default) removes that owner reference. This also applies to claims that no current `volumeClaims` entry refers to any more, whatever state the pod is in.
- An existing claim can be taken over by setting `claimName` and labelling the claim `odickins.github.io/singleton=<singleton>`. A claim with an owner reference to anything but a Singleton (for example a StatefulSet that was not deleted with `--cascade=orphan`) is refused with `ClaimOwnedElsewhere`; the operator does not remove that reference itself. A reference to another Singleton is removed when the claim is adopted.
- Two pods must never write to one claim. The claims admission policy stops a claim's label moving straight from one Singleton to another, and before it creates a pod the operator checks that no other pod (running or terminating) mounts one of its claims; until then it waits with `ClaimInUse`.
- `LegacyStorage` translates the removed `spec.storage` field for Singletons created before it was removed.

## Node-loss recovery

`NodeStep` in `SingletonReconciler` runs before everything else except a deleting Singleton. It only acts on our own pod, on the node that `ObserveNode` reported as `NodeLost`:

| Situation | Decision |
|---|---|
| Recovery off | `Wait(NodeLost)`: report and wait for a human. |
| Node object deleted | `Wait(PodTerminating)`: Kubernetes' pod garbage collector removes the pod. |
| Pod not evicted yet, all its tolerations matching `node.kubernetes.io/unreachable` have no limit | `Wait(NodeLostNeverEvicted)`: it will never be evicted, so it is never recovered. |
| Pod not evicted yet | `Wait(NodeLostAwaitingEviction)`. A drifted pod waits too: deleting it ourselves would skip Kubernetes' eviction wait. |
| Pod already force-deleted (grace period 0), waiting for finalizers | `Wait(PodTerminating)`: another force delete would change nothing. |
| Pod deleted before the loss, all its tolerations matching `node.kubernetes.io/unreachable` have no limit | `Wait(NodeLostNeverEvicted)`. |
| Pod deleted (evicted, or before the loss), before the deadline | `Wait(NodeLostRecoveryPending)` until the deadline. |
| Pod deleted, past the deadline | `ForceDeletePod`: grace period 0, UID precondition. |

A pod counts as evicted when it has the `DisruptionTarget` condition with reason `DeletionByTaintManager`. For an evicted pod the deadline is `deletionTimestamp + timeout`, and at least `creationTimestamp + timeout`. The creation floor stops a pod pinned to the lost node from being created and force-deleted in a tight loop, because a force delete does not count towards the restart back-off.

A pod deleted before its node was lost (by a spec change, or by hand) says nothing about the partition through its `deletionTimestamp`, and its containers may still be running there. Its deadline is also at least the time the node was lost, plus its `node.kubernetes.io/unreachable` toleration (`UnreachableToleration`: the smallest matching `tolerationSeconds`, 0 when none matches), plus the timeout: the same delay an eviction would have given it.

Settings come from `spec.nodeLossRecovery`, falling back field by field to the operator defaults (`NodeLossRecoveryPolicy.FromEnvironment`, set by the Helm values `nodeLossRecovery.*`).

## Admission policies

The chart installs three `ValidatingAdmissionPolicy` objects (Kubernetes 1.30 or later). They back up what the operator cannot enforce by itself:

- **Singleton spec:** `restartPolicy` must be `Always` or unset, the name is at most 63 characters, storage sizes must be positive, claim names must be unique, and a `volumeClaims` entry's name must not clash with a template volume. The operator also refuses duplicate claim names itself, because the policy is optional.
- **Pods:** apart from the operator's own service account, nobody may add, change or remove the Singleton label or owner reference, or the template hash, and nobody may edit a Singleton pod's containers in place, including an in-place resize through `pods/resize`. `kubectl debug` (ephemeral containers) still works.
- **Claims:** nobody may change a claim's `odickins.github.io/singleton` label from one Singleton to another in one step. Adding the label (a takeover) and removing it stay allowed.

## High availability and health

- The chart runs two replicas, spread across nodes, with a PodDisruptionBudget. KubeOps leader election (a Lease named `<release>-leader` in the operator's namespace) ensures that only one replica reconciles.
- `ProbeServer` serves `/healthz`, `/readyz` and `/metrics` on port 8080 with `HttpListener`. Leaving out ASP.NET keeps the AOT binary small.
- `/healthz` fails if the leader has Singletons to manage but has not reconciled any for too long (`ReconcileLivenessMonitor`). The kubelet then restarts it, and the standby takes over.
- `/readyz` is ready once the host has started, including on the standby, so the PodDisruptionBudget counts both replicas.
- Only the leader reports `singleton_phase`. Standbys report zero, so values are not double-counted.

## Generated files

The CRD (`charts/singleton-operator/templates/crd-singletons.yaml`) and the operator's ClusterRole rules (`charts/singleton-operator/files/clusterrole-rules.yaml`) are generated by `build/CrdGen` from `V1Singleton` and the controller's `[EntityRbac]` attributes. Never edit them by hand: run `./build/generate-crds.ps1`. CI runs it with `-Check` and fails on any drift.

## Testing

- **Unit tests** (`tests/Operator.Core.Tests`) cover the pure core: decisions, back-off, status, pod building, storage, node loss and validation. The clock is a parameter, so the tests are deterministic.
- **End-to-end tests** (`test/e2e.ps1`) build the image, install the chart on a kind cluster, and check the guarantees against a real API server.
