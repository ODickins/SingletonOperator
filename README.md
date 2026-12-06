<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/singleton-operator-logo-dark.svg">
    <img alt="Singleton Operator" src="docs/brand/singleton-operator-logo.svg" width="460">
  </picture>
</p>

# Singleton Operator

A Kubernetes operator that adds a `Singleton` workload kind. You declare that you want a single replica of something running, and Kubernetes takes care of it. It starts the pod, replaces it if it fails or is deleted, and makes sure there is never more than one copy running at the same moment.

## Getting started

1. **[Install the operator with Helm](docs/install.md):** prerequisites, the chart, common values, [upgrading](docs/install.md#upgrading) and uninstalling.
2. **[Declare a Singleton](docs/declaring-a-singleton.md):** how to write one in YAML, add storage, change it, and move over from a StatefulSet.

## Why a different operator?

Kubernetes has no built-in kind for "exactly one stateful pod":

- A **StatefulSet** manages an ordered, scalable set of pods. It keeps state, but it is built to scale out.
- A **Deployment** drops the ordering, but does not keep state between pods.
- A bare **Pod** with `restartPolicy: Always` restarts its containers in place, but nothing recreates the pod once it is deleted, evicted or drained.

A Singleton fills that gap. It is for an app that:

- has state,
- must only ever run as one copy, so an administrator should not be able to change the replica count by accident,
- should still be orchestrated like any other workload: recreated when it fails, and moved to another node during maintenance.

The operator stays as close as possible to a StatefulSet, minus `replicas`. It is a single pod with some management on top. It restarts when it fails and moves when its node is drained.

## The at-most-one guarantee

A Singleton never has more than one pod at any moment, and that pod is never scaled. The guarantee rests on the following rules. The one exception is [node-loss recovery](#recovering-from-a-lost-node-opt-in), which you have to opt in to.

- **One fixed name.** The pod has the same name as the Singleton (Singleton `my-service` → pod `my-service`), and the operator never uses `generateName`. The API server refuses a second object with the same name, so a second pod cannot exist, even briefly, even if the operator makes a mistake.
- **Replace only once the old pod is gone.** While the old pod object still exists, including while it is `Terminating`, the operator waits. It creates the replacement only after the old object has been removed.
- **Recreate, never roll.** A change to `spec.template` deletes the old pod first and creates the new one once it is gone. There is no surge and no overlap, unlike a Deployment's rolling update.
- **Failed pods are cleaned up first.** A pod that has finished (`Failed` or `Succeeded`) is deleted, and its replacement is created on a later pass. `restartPolicy` is always forced to `Always`.
- **Deletes are aimed at one exact pod.** Every delete carries a UID precondition, so a newer pod with the same name is never removed by mistake.
- **Only its own pods.** The operator only manages a pod that it controls (an owner reference with the Singleton's UID) and that carries the `odickins.github.io/singleton` label. If someone else's pod already has the name, the operator leaves it alone and reports `PodNameConflict` instead of creating a pod of its own.
- **Only its own claims.** A claim that belongs to another Singleton or to nobody is never mounted. The Singleton reports `ClaimNameConflict` and waits, and a working pod is not deleted for a spec change while its replacement cannot start.
- **Admission policies (Helm chart, on by default).** Only the operator may label a pod as a Singleton's pod, make a Singleton its owner, or change its template hash. Nobody may edit a Singleton pod's containers in place (for example with `kubectl set image`); the change has to go through the Singleton's `spec.template`.
- **One active operator.** The chart runs two operator replicas, but only the holder of the leader lease reconciles. The other stands by.

## Recovering from a lost node (opt-in)

There is one case a Singleton does not recover from by default: a node that stops responding.

When a node goes silent, Kubernetes marks it `Ready=Unknown`. Once the pod's `node.kubernetes.io/unreachable` toleration runs out (300 seconds by default), Kubernetes evicts the pod. But only the kubelet on that node can confirm the containers have stopped, and the kubelet is unreachable. So the pod stays `Terminating` forever, and because a replacement would need the same name, no replacement can start. A StatefulSet with `replicas: 1` gets stuck in exactly the same way. By default the Singleton reports `Ready=False`, reason `NodeLost`, and waits for someone to delete the Node object or force-delete the pod.

You can opt in, per Singleton, to having the operator move the pod on by itself:

```yaml
spec:
  nodeLossRecovery:
    enabled: true
    timeoutSeconds: 60   # optional: seconds after the eviction's deletion deadline (default 60)
```

When it fires: only when **all** of these hold.

1. The pod's node is unreachable (`Ready=Unknown`). A node that reports `Ready=False` still has a working kubelet, so nothing is done.
2. Kubernetes has evicted the pod with its normal timers, so the pod is `Terminating`. The operator never starts the eviction itself. (A pod that was already `Terminating` when the node was lost counts too, but it also waits as long as an eviction would have: until its `node.kubernetes.io/unreachable` toleration has run out after the node was lost, **plus** `timeoutSeconds`.)
3. The pod's deletion deadline (`deletionTimestamp`, which already includes its termination grace period) **plus** `timeoutSeconds` has passed.

The operator then force-deletes the pod (grace period 0, guarded by its UID) and creates the replacement on a healthy node.

> [!WARNING]
> **Opting in means accepting that two copies may run at once.** A force delete removes the pod *object*; it does not stop the containers. A node that is only cut off from the network, not dead, may still be running the old copy while the new one starts elsewhere: two pods, and two writers to anything outside the cluster. This is by design in Kubernetes: nothing can confirm the state of a node it cannot reach. `timeoutSeconds` is a delay, not proof. Only opt in if your app can tolerate that, for example because its storage cannot be attached to two nodes at once, or because it guards against a second writer itself.

> [!TIP]
> **Add a second safeguard.** If you opt in, we recommend pairing it with something below the operator that can only ever let one copy run, for example storage that can only be attached to one node at a time. [HyperVolume](https://github.com/ODickins/HyperVolume) is one such option: its PersistentVolumeClaims can only be attached to one node, even during a network split, so a second copy started elsewhere cannot mount the data while the old one still holds it. The operator keeps the pod count at one; the storage makes sure only one running instance can actually write.

Recovery does not fire when:

- every toleration of the pod that matches `node.kubernetes.io/unreachable` has no time limit (one with a limit wins), because Kubernetes never evicts it. The Singleton reports this in its `NodeLost` message;
- Kubernetes has paused evictions, as it does during large or total zone outages;
- the Node object has been deleted. Kubernetes' pod garbage collector removes the pod in that case, without the operator.


## Status and metrics

### Status

```powershell
kubectl get sgl -A
```

```text
NAMESPACE   NAME         PHASE     POD          RESTARTS   AGE
apps        my-service   Running   my-service   2          3d
```

Add `-o wide` for the node the pod runs on and its IP (`status.nodeName`, `status.podIP`):

```text
NAMESPACE   NAME         PHASE     POD          RESTARTS   NODE     IP          AGE
apps        my-service   Running   my-service   2          node-1   10.42.1.7   3d
```

`status.phase` is one of:

| Phase | Meaning |
|---|---|
| `Pending` | The pod (or a claim) is being created, or the pod is not running yet. |
| `Running` | The pod is running. |
| `Restarting` | The pod is being replaced: it failed, was deleted, or the spec changed. |
| `Terminating` | The old pod is still shutting down, or the Singleton is being deleted. |
| `Failed` | Blocked until someone acts, for example a name clash with a pod or claim the operator does not own. |
| `Suspended` | `spec.suspend` is `true` and the pod is gone. See [Stopping and starting](docs/declaring-a-singleton.md#stopping-and-starting). |

Three conditions give the detail. Each has a `reason` and a human-readable `message`:

| Condition | True when | Common `False` reasons |
|---|---|---|
| `Ready` | The pod is ready. | `PodMissing`, `PodNotReady`, `PodTerminating`, `PodTerminated`, `SpecChanged`, `BackOff`, `PodNameConflict`, `ClaimNameConflict`, `ClaimOwnedElsewhere`, `ClaimInUse`, `DuplicateClaimName`, `NodeLost`, `Suspended`, `Rejected` (the API server refused the pod, e.g. an invalid template) |
| `PodScheduled` | The pod is bound to a node. | `PodMissing`, or the scheduler's own reason, e.g. `Unschedulable` |
| `StorageBound` | Every claim is bound (or there are none: `NoStorage`). | `ClaimMissing`, `ClaimPending`, `ClaimTerminating`, `ClaimNameConflict`, `ClaimOwnedElsewhere` |

`StorageBound` can be `True` with reason `ClaimSpecDiffers`: the claim is bound, but `volumeClaims` asks for something different (a bigger size, another class). The operator never edits a claim, so it reports the difference instead.

The status also records `restartCount`, `lastRestartTime` and the restart back-off: `consecutiveFailures` and `backoffUntil`. A pod that keeps failing is replaced at once the first time, then after 10s, 20s, 40s and so on, up to 5 minutes. The count resets once a pod runs for 10 minutes, or when the spec changes.

```powershell
kubectl describe sgl my-service
```

### Events

The operator records events on the Singleton: `PodCreated`, `PodRestarted`, `PodDeleted` (including a pod stopped because the Singleton is suspended), `ClaimCreated`, `ClaimOwned`, `ClaimReleased`, `BackOff`, `Rejected`, `ReconcileFailed`, `NodeLost` (a pod force-deleted by node-loss recovery), and `StorageFieldRemoved` (a warning that the Singleton still uses the removed `spec.storage`; see [Migrating from `spec.storage`](docs/declaring-a-singleton.md#migrating-from-specstorage)).

### Metrics

The operator serves Prometheus metrics on port 8080 at `/metrics`. Set `metrics.serviceMonitor.enabled=true` to have the Prometheus Operator scrape them.

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `singleton_phase` | gauge | `phase` | Number of Singletons in each phase. Only the leader reports; standbys report zero. |
| `singleton_pod_restarts_total` | counter | | Pods the operator replaced (failed, deleted or spec changed). |
| `singleton_reconcile_total` | counter | `action`, `outcome` | Reconciles by the action decided and its outcome. |

For example, alert on `singleton_phase{phase="Failed"} > 0`, or on a high `rate(singleton_pod_restarts_total[15m])`.

The same port serves `/healthz` (fails if the reconcile loop stalls) and `/readyz`, which the chart uses for the operator's own probes.

## Building from source

There is no single build script: the solution builds with `dotnet`, and PowerShell scripts in `build/` and `test/` cover the rest.

You need:

- [.NET SDK 11](https://dot.net) (pinned in `global.json`)
- PowerShell 7.3 or later
- Docker, to build the image
- Helm and [kubeconform](https://github.com/yannh/kubeconform), to lint the chart
- [kind](https://kind.sigs.k8s.io/) and kubectl, for the end-to-end tests

Build and run the unit tests. Warnings are treated as errors:

```powershell
dotnet build -c Release
```

```powershell
dotnet test -c Release --no-build
```

Build the container image (Native AOT on a chiseled base image). Add `-Alpine` for a musl build, or `-Push` to push it:

```powershell
./build/build-image.ps1 -Image ghcr.io/<you>/singleton-operator -Tag dev
```

The CRD and the operator's ClusterRole rules in the chart are generated from the C# types. After changing `V1Singleton` or the controller's RBAC attributes, regenerate them and commit the result. CI fails if they drift (`-Check`):

```powershell
./build/generate-crds.ps1
```

Lint the chart (`helm lint` plus kubeconform, across the main value combinations):

```powershell
./build/lint-chart.ps1
```

Run the end-to-end tests. This creates a kind cluster, builds and loads the image, installs the operator with the chart, and checks the guarantees against a real cluster:

```powershell
./test/e2e.ps1 -DeleteCluster
```

Releases are built by GitHub Actions: pushing a `v*` tag runs the full CI, then publishes the signed image and the chart to GHCR.

## Contributing

Contributions are welcome. Open an issue to report a bug or discuss an idea, or send a pull request. Please make sure the build, unit tests, CRD check and chart lint pass first; CI runs the same steps, plus the end-to-end tests.

For how the operator is designed and how the code fits together, see [docs/architecture.md](docs/architecture.md).

## License

Licensed under the [Apache License, Version 2.0](https://www.apache.org/licenses/LICENSE-2.0). See [`LICENSE`](LICENSE).
