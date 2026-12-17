<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/singleton-operator-logo-dark.svg">
    <img alt="Singleton Operator" src="docs/brand/singleton-operator-logo.svg" width="460">
  </picture>
</p>

# Singleton Operator

A Kubernetes operator that adds a `Singleton` workload kind. You declare that you want a single replica of something running, and Kubernetes takes care of it. It starts the pod, replaces it if it fails or is deleted, and makes sure there is never more than one copy running at the same moment.

## Quick start

You need Kubernetes 1.30 or later and Helm 3.8 or later. Install the operator once per cluster:

```powershell
helm install singleton-operator oci://ghcr.io/odickins/charts/singleton-operator --version 0.1.0 --namespace singleton-system --create-namespace
```

The chart pins the operator image (`ghcr.io/odickins/singleton-operator`) by the digest of the signed release, so nothing else needs setting. Then declare a Singleton, here [Uptime Kuma](https://github.com/louislam/uptime-kuma) with a 2Gi data volume, and a Service in front of it. Save it as `uptime-kuma.yaml`:

```yaml
apiVersion: odickins.github.io/v1
kind: Singleton
metadata:
  name: uptime-kuma               # also the pod's name
spec:
  storage:
    - name: data                  # creates the claim uptime-kuma-data (ReadWriteOncePod)
      size: 2Gi
      mountPath: /app/data        # mounted in every container
  template:                       # a normal pod template
    spec:
      containers:
        - name: uptime-kuma
          image: louislam/uptime-kuma:1
          ports:
            - name: http
              containerPort: 3001
---
apiVersion: v1
kind: Service
metadata:
  name: uptime-kuma
spec:
  selector:
    odickins.github.io/singleton: uptime-kuma   # the operator puts this label on the pod
  ports:
    - name: http
      port: 3001
      targetPort: http
```

Apply it and watch it start (`sgl` is the short name for `singletons`; `-o wide` adds the node and pod IP):

```powershell
kubectl apply -f uptime-kuma.yaml
kubectl get sgl uptime-kuma -o wide --watch
```

`kubectl describe sgl uptime-kuma` shows the conditions and events, which say what the Singleton is waiting for. If it stays `Pending` with `StorageBound` reason `ClaimPending`, your storage may not support `ReadWriteOncePod`; see [Access modes](docs/declaring-a-singleton.md#access-modes). Delete the pod (`kubectl delete pod uptime-kuma`) and the operator creates a new one once the old one is gone. The full example, with probes and resources, is [`examples/uptime-kuma.yaml`](examples/uptime-kuma.yaml).

## Getting started

1. **[Install the operator with Helm](docs/install.md):** prerequisites, the chart, common values, [upgrading](docs/install.md#upgrading) and uninstalling. Install it [once per cluster](docs/install.md#one-install-per-cluster): one install manages Singletons in every namespace, and a second install would block both from creating Singleton pods.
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

A Singleton is a single pod with some management on top: a pod template, plus a short `storage` list for its persistent volumes. It restarts when it fails and moves when its node is drained.

## The at-most-one guarantee

A Singleton never has more than one pod at any moment, and that pod is never scaled. The guarantee rests on the following rules. The one exception is [node-loss recovery](#recovering-from-a-lost-node-opt-in), which you have to opt in to.

- **One fixed name.** The pod has the same name as the Singleton (Singleton `my-service` → pod `my-service`), and the operator never uses `generateName`. The API server refuses a second object with the same name, so a second pod cannot exist, even briefly, even if the operator makes a mistake.
- **Replace only once the old pod is gone.** While the old pod object still exists, including while it is `Terminating`, the operator waits. It creates the replacement only after the old object has been removed.
- **Recreate, never roll.** A change to `spec.template` deletes the old pod first and creates the new one once it is gone. There is no surge and no overlap, unlike a Deployment's rolling update.
- **Failed pods are cleaned up first.** A pod that has finished (`Failed` or `Succeeded`) is deleted, and its replacement is created on a later pass. `restartPolicy` is always forced to `Always`.
- **Deletes are aimed at one exact pod.** Every delete carries a UID precondition, so a newer pod with the same name is never removed by mistake.
- **Only its own pods.** The operator only manages a pod that it controls (an owner reference with the Singleton's UID) and that carries the `odickins.github.io/singleton` label. If someone else's pod already has the name, the operator leaves it alone and reports `PodNameConflict` instead of creating a pod of its own.
- **Only its own claims.** A claim that belongs to another Singleton or to nobody is never mounted. The Singleton reports `ClaimNameConflict` and waits, and a working pod is not deleted for a spec change while its replacement cannot start.
- **One pod per claim.** Claims the operator creates default to the `ReadWriteOncePod` access mode, so Kubernetes itself refuses any other pod (a debug pod, a backup job) that mounts the claim, on any node. It needs storage that supports it; see [Access modes](docs/declaring-a-singleton.md#access-modes) for how to opt back to `ReadWriteOnce`.
- **Admission policies (Helm chart, on by default).** Only the operator may label a pod as a Singleton's pod, make a Singleton its owner, or change its template hash. Nobody may edit a Singleton pod's containers in place (for example with `kubectl set image`); the change has to go through the Singleton's `spec.template`.
- **One active operator.** The chart runs two operator replicas, but only the holder of the leader lease reconciles. The other stands by.

## Recovering from a lost node (opt-in)

There is one case a Singleton does not recover from by default: a node that stops responding.

When a node goes silent, Kubernetes marks it `Ready=Unknown`. Once the pod's `node.kubernetes.io/unreachable` toleration runs out (300 seconds by default), Kubernetes evicts the pod. But only the kubelet on that node can confirm the containers have stopped, and the kubelet is unreachable. So the pod stays `Terminating` forever, and because a replacement would need the same name, no replacement can start. A StatefulSet with `replicas: 1` gets stuck in exactly the same way. By default the Singleton reports `Ready=False`, reason `NodeLost`, and waits for someone to act (see [Moving the pod on by hand](#moving-the-pod-on-by-hand)).

You can opt in, per Singleton, to having the operator move the pod on by itself:

```yaml
spec:
  nodeLossRecovery:
    enabled: true
    timeoutSeconds: 60   # optional: seconds added to each deadline below (default 60)
```

When it fires: only when **all** of these hold.

1. The pod's node is unreachable (`Ready=Unknown`). A node that reports `Ready=False` still has a working kubelet, so nothing is done.
2. Kubernetes has evicted the pod with its normal timers, so the pod is `Terminating`. The operator never starts the eviction itself. (A pod that was already `Terminating` when the node was lost counts too.)
3. Kubernetes is still evicting from the node: the node carries the `node.kubernetes.io/unreachable:NoExecute` taint. This is the taint Kubernetes evicts on, and the one it holds back or removes when it pauses evictions. It is checked on every pass, right up to the force delete.
4. Each of these, **plus** `timeoutSeconds`, has passed:
   - the pod's deletion deadline (`deletionTimestamp`, which already includes its termination grace period);
   - the loss itself: when the node went silent, or when Kubernetes tainted it, or when the pod was created, whichever is latest. For an ordinary eviction this is earlier than the deletion deadline and changes nothing; it is what makes a pod evicted before the current loss (for example under `node.kubernetes.io/not-ready` while its kubelet still reported, or before an eviction pause) wait `timeoutSeconds` after this one;
   - for a pod being deleted without an eviction (already being deleted when the node was lost, or deleted since by hand or by the garbage collector), the time an eviction from this loss was due: its `node.kubernetes.io/unreachable` toleration after the loss as above, so it waits as long as an eviction would have;
   - the eviction itself, as the pod records it (its `DisruptionTarget` condition), for a pod that was already being deleted when Kubernetes evicted it (its deletion deadline is then the earlier delete's).

The operator then force-deletes the pod (grace period 0, guarded by its UID) and creates the replacement on a healthy node. While it waits, the Singleton's `NodeLost` message gives the time of the force delete.

> [!WARNING]
> **Opting in means accepting that two copies may run at once.** A force delete removes the pod *object*; it does not stop the containers. A node that is only cut off from the network, not dead, may still be running the old copy while the new one starts elsewhere: two pods, and two writers to anything outside the cluster. This is by design in Kubernetes: nothing can confirm the state of a node it cannot reach. `timeoutSeconds` is a delay, not proof. Only opt in if your app can tolerate that, for example because its storage cannot be attached to two nodes at once, or because it guards against a second writer itself.

> [!TIP]
> **Add a second safeguard.** If you opt in, we recommend pairing it with something below the operator that can only ever let one copy run, for example storage that can only be attached to one node at a time. [HyperVolume](https://github.com/ODickins/HyperVolume) is one such option: its PersistentVolumeClaims can only be attached to one node, even during a network split, so a second copy started elsewhere cannot mount the data while the old one still holds it. The operator keeps the pod count at one; the storage makes sure only one running instance can actually write.

Recovery does not fire when:

- every toleration of the pod that matches `node.kubernetes.io/unreachable` has no time limit (one with a limit wins; a limit of 100 years or more counts as none), and Kubernetes has not evicted the pod, because then it never will. A pod that Kubernetes did evict, for example under `node.kubernetes.io/not-ready` or another `NoExecute` taint before the node went silent, is recovered as usual. The Singleton reports this in its `NodeLost` message, with what you can do by hand: once you know the node is down, taint it out of service, delete the Node object, or force-delete the pod;
- Kubernetes has paused evictions, as it does during large or total zone outages. Many nodes going `Unknown` at once more often means the control plane lost contact than that the nodes died, so this is when the old copy is most likely still running. The node lifecycle controller then stops tainting nodes (and in a total outage removes the taints it set), and while a node has no `node.kubernetes.io/unreachable:NoExecute` taint the operator force-deletes nothing on it. That includes a pod that was evicted before the pause, and a pod that was already being deleted (by a spec change, a suspend or by hand) when the node was lost. The Singleton says so in its `NodeLost` message. Recovery carries on once Kubernetes taints the node again: every pod then waits `timeoutSeconds` after the new taint, and a pod deleted without an eviction its toleration after the new taint plus `timeoutSeconds`, as a fresh eviction would;
- the Node object has been deleted. Kubernetes' pod garbage collector removes the pod in that case, without the operator;
- the operator may not read the node (`get` on `nodes`, for example a custom role with `rbac.create=false`). It then never force-deletes anything. When its own pod is terminating, or running but not ready, and nothing else explains that first (a suspend, a spec change, a claim problem), the Singleton reports `Ready=False`, reason `NodeForbidden`, with the API server's refusal, and records a `Forbidden` warning event, so the missing permission shows before a node is lost. A ready pod's node is not read, so the event comes again each time the pod stops being ready (a readiness-probe flap, a restart, a new pod) while the read is still refused;
- the pod stuck on the node is not the Singleton's own and was not left by an earlier Singleton of the same name (for example a pod orphaned with `--cascade=orphan`). The operator never force-deletes such a pod; the Singleton reports `NodeLost`, naming the pod and the node, and waits for you to move it on by hand. (While the Singleton is suspended it reports `Suspended` instead, and says the pod will still hold the name once it is resumed.)

Two cases where the pod is not simply the Singleton's own:

- **You deleted the Singleton and created it again** (same name) while its node was lost. The old pod stays `Terminating` on that node and holds the name. The new Singleton reports `NodeLost` and names the old pod and the deleted Singleton's UID. If the new Singleton has recovery on, it treats the old pod exactly like its own: the same conditions above, and the force delete is guarded by the old pod's UID. It only does this for a pod that unmistakably belongs to an earlier Singleton of that name that no longer exists: the operator's label, and an owner reference to a Singleton with that name but a different UID. It checks with the API server first that no such Singleton exists.
- **You deleted the Singleton with `--cascade=foreground`.** Kubernetes keeps the Singleton until its pod is gone. With recovery on, the operator still force-deletes the pod under the same conditions, so the deletion can finish; with recovery off, the Singleton reports `NodeLost` while it waits. The operator usually notices a Singleton being deleted this way within seconds (when Kubernetes deletes its pod), at the latest within 2 minutes, and then checks it every 30 seconds (sooner when the deadline is near), so the force delete can come a little after the deadline. The garbage collector usually deletes the pod before Kubernetes evicts it, and Kubernetes then marks it evicted when its toleration runs out, so the pod waits for its deletion deadline, its toleration after the loss, and that eviction, each plus `timeoutSeconds`. With `--cascade=orphan` the pod is to be kept, so the operator leaves it alone.

### Moving the pod on by hand

Whether or not recovery is on, you can move the pod on yourself once you know the node is shut down, or fenced from its storage and its clients. A node that is only cut off from the control plane may still reach both, for example storage on a separate network (SAN, a dedicated iSCSI network) or an NFS or other `ReadWriteMany` volume, where a detach fences nothing.

- **Taint the node out of service** ([non-graceful node shutdown](https://kubernetes.io/docs/concepts/cluster-administration/node-shutdown/#non-graceful-node-shutdown)). This is the safest option:

  ```powershell
  kubectl taint nodes <node> node.kubernetes.io/out-of-service=nodeshutdown:NoExecute
  ```

  Kubernetes then force-deletes the pods on the node and detaches their volumes from it straight away, and the operator creates the replacement on a healthy node. The taint is your statement that the node is down: if it is in fact still running, you get two copies, exactly as with a force delete. Remove the taint once the node is back and clean. A pod that tolerates every taint (a toleration with `operator: Exists` and no key) is not evicted by it, and Kubernetes only force-deletes pods that are already terminating, so for such a pod that is still running, delete the Node object or force-delete the pod instead.
- **Delete the Node object** (`kubectl delete node <node>`). Kubernetes' pod garbage collector removes its pods within about a minute.
- **Force-delete the pod** (`kubectl delete pod <pod> --grace-period=0 --force`).

The operator does not look for the `out-of-service` taint and does not need to: once Kubernetes has removed the pod, the Singleton simply creates a new one. If recovery is on as well, the operator and Kubernetes may both try to force-delete the same pod; whichever comes second finds it gone, and nothing else happens. What the out-of-service taint adds over the operator's own force delete, or over a manual one, is the immediate volume detach. After a plain force delete, a volume that only one node can attach at a time stays attached to the lost node until the attach-detach controller stops waiting for it to be unmounted (6 minutes by default), so the replacement waits in `ContainerCreating` until then.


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
| `Failed` | Blocked until someone acts, for example a name clash with a pod or claim the operator does not own, or a permission the operator lacks. |
| `Suspended` | `spec.suspend` is `true` and the pod is gone. See [Stopping and starting](docs/declaring-a-singleton.md#stopping-and-starting). |

Four conditions give the detail. Each has a `reason` and a human-readable `message`; a condition not observed yet is `Unknown`, reason `NotObserved`:

| Condition | True when | Common `False` reasons |
|---|---|---|
| `Ready` | The pod is ready. | `PodMissing`, `PodNotReady`, `PodTerminating`, `PodTerminated`, `SpecChanged`, `BackOff`, `PodNameConflict`, `ClaimNameConflict`, `ClaimOwnedElsewhere`, `ClaimInUse`, `ClaimUsersUnknown` (the pods in the namespace could not be listed, so the claims are not known to be free; the message carries the error, and a refused list (403) also records a `Forbidden` warning event), `DuplicateClaimName`, `NodeLost`, `NodeForbidden` (node-loss recovery is on, the pod is not ready or is terminating, and the operator may not read its node, so recovery cannot work; the pod is not touched), `Suspended`, `Rejected` (the API server refused the pod, e.g. an invalid template), `Forbidden` (the operator may not read the pod or a claim, e.g. a trimmed role; the message names the refused request; retried every 30s. The pod, if any, is left as it is and may still be running: its state is not tracked, and the pod, node and IP shown are the last ones observed) |
| `PodScheduled` | The pod is bound to a node. | `PodMissing`, or the scheduler's own reason, e.g. `Unschedulable` |
| `StorageBound` | Every claim is bound (or there are none: `NoStorage`). | `ClaimMissing`, `ClaimPending`, `ClaimTerminating`, `ClaimNameConflict`, `ClaimOwnedElsewhere`, `DuplicateClaimName` |
| `ClaimOwnership` | Every claim's owner references match its `storage` entry's `retainOnDelete` (or there are no claims: `NoClaims`). | `ClaimsNotListed` (status `Unknown`: the claims labelled for the Singleton could not be listed before the condition was first set; once it is set, a failed list keeps the last value), `Updating`, `DuplicateClaimName` (two entries resolve to one claim, so no entry's claim is changed), `Rejected` (the API server refused the owner-reference change, e.g. an admission policy or a role without `persistentvolumeclaims/patch` or `singletons/finalizers`; retried on every reconcile) |

`ClaimOwnership=False` with reason `Rejected` does not change the phase or `Ready`: the owner references only decide whether the garbage collector deletes a claim with the Singleton, so the pod is still created, replaced and reported as usual. For a retained claim (`retainOnDelete: true`, or a claim no entry refers to any more) it means the claim named in the message would be deleted with the Singleton, so remove that owner reference by hand before deleting the Singleton. `kubectl get sgl` does not show it (the phase stays as it is): alert on the `singleton_claim_ownership_rejected` metric (see [Metrics](#metrics)), or check with `kubectl describe sgl`. The one exception is a claim taken over from another Singleton that still carries that Singleton's owner reference (usually an earlier Singleton of the same name): the garbage collector deletes the claim once that Singleton is gone, so no new pod is started on it, and the Singleton reports phase `Failed` with `Ready=False`, reason `Rejected`, until the reference is gone. A pod that is already running is left alone.

`StorageBound` can be `True` with reason `ClaimSpecDiffers`: the claim is bound, but its `storage` entry asks for something different (a bigger size, another class). The operator never edits a claim, so it reports the difference instead. `ClaimPending` that does not clear on a claim with the default `ReadWriteOncePod` usually means the storage does not support that mode; see [Access modes](docs/declaring-a-singleton.md#access-modes).

The status also records `restartCount`, `lastRestartTime` and the restart back-off: `consecutiveFailures` and `backoffUntil`. A pod that keeps failing is replaced at once the first time, then after 10s, 20s, 40s and so on, up to 5 minutes. The count resets once a pod runs for 10 minutes, or when the spec changes. Both counts hold up when the API server is struggling: a failure is recorded before the failed pod is deleted, a status write that fails with a 5xx, 429, timeout or network error is retried three times within at most 10 seconds, and a restart whose status write was lost anyway is counted on the next reconcile (the status keeps the pod UIDs it has counted, `podUID` and `lastFailedPodUID`, so nothing is counted twice). If the failure still cannot be recorded, the failed pod is kept only as long as the back-off it earned (at most 5 minutes, counted from when it ended and, in case the node's clock is wrong, from when the operator started keeping it), with a `FailureNotRecorded` Warning event, and then replaced anyway.

```powershell
kubectl describe sgl my-service
```

### Events

The operator records events on the Singleton: `PodCreated`, `PodRestarted`, `PodDeleted` (including a pod stopped because the Singleton is suspended), `ClaimCreated`, `ClaimOwned`, `ClaimReleased`, `ClaimOwnershipRejected` (a warning when a claim's owner-reference change is refused, recorded when the refusal first appears or changes), `BackOff`, `Rejected`, `Forbidden` (a warning when a read the operator needs is refused, recorded when the refusal first appears or changes; this includes the pod list that must succeed before a pod with claims is created; for the node read node-loss recovery needs, also each time the pod stops being ready while it is refused), `ReconcileFailed` (an unexpected error; the Singleton then reports `Ready=False`, reason `Rejected`, with the error), `FailureNotRecorded` (a warning when a pod failure could not be written to the status; see above), and `NodeLost` (a pod force-deleted by node-loss recovery).

### Metrics

The operator serves Prometheus metrics on port 8080 at `/metrics`. Set `metrics.serviceMonitor.enabled=true` to have the Prometheus Operator scrape them. The endpoint is unauthenticated; it exposes only counts, never Singleton names or namespaces. To limit who can reach it, enable the chart's optional NetworkPolicy ([network policy and metrics](docs/install.md#network-policy-and-metrics)).

| Metric | Type | Labels | Meaning |
|---|---|---|---|
| `singleton_phase` | gauge | `phase` | Number of Singletons in each phase. Only the leader reports; standbys report zero, and a replica forgets what it counted as soon as it stops leading. |
| `singleton_claim_ownership_rejected` | gauge | | Number of Singletons whose `ClaimOwnership` condition is `False` with reason `Rejected`. Only the leader reports; standbys report zero, and a replica forgets what it counted as soon as it stops leading. |
| `singleton_pod_restarts_total` | counter | | Pods the operator replaced (failed, deleted or spec changed). |
| `singleton_reconcile_total` | counter | `action`, `outcome` | Reconciles by the action decided and its outcome. |
| `singleton_leader_election_errors_total` | counter | | Requests for the operator's leader Lease that failed: refused (for example `403`), not answered, or unable to reach the API server. Losing a race to another replica is not counted. Every replica reports its own; each failure is also logged as a warning, at most once a minute. |

For example, alert on `singleton_phase{phase="Failed"} > 0`, or on a high `rate(singleton_pod_restarts_total[15m])`. Also alert on `singleton_claim_ownership_rejected > 0`: a refused claim owner-reference change does not make a working Singleton `Failed`, and for a retained claim it means deleting the Singleton deletes that claim. The `ClaimOwnership` condition names the claim; the `ClaimOwnershipRejected` event is recorded only once and expires with the cluster's event TTL (an hour by default), so do not rely on it alone. Alert as well on a lasting `rate(singleton_leader_election_errors_total[5m]) > 0`: a replica that is refused its Lease or cannot reach the API server cannot lead, and if no replica can, no Singleton is reconciled.

```yaml
- alert: SingletonClaimOwnershipRejected
  expr: singleton_claim_ownership_rejected > 0
  for: 10m
  annotations:
    summary: A Singleton's claim owner references do not match retainOnDelete
    description: Find it with kubectl get sgl -A -o yaml and look for the ClaimOwnership condition with reason Rejected. For a retained claim, remove its owner reference before deleting the Singleton.
```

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

Build the container image (Native AOT on a chiseled base image) for the host's architecture. Add `-Alpine` for a musl build, or `-Push` to push it. The Dockerfile maps the target architecture to the .NET runtime identifier, so `docker buildx build --platform linux/amd64,linux/arm64 .` builds both (a foreign architecture runs under QEMU, which is slow for a Native AOT compile):

```powershell
./build/build-image.ps1 -Image ghcr.io/<you>/singleton-operator -Tag dev
```

The CRD and the operator's ClusterRole rules in the chart are generated from the C# types. After changing `V1Singleton`, the controller's RBAC attributes or the KubernetesClient version (which defines the pod template schema), regenerate them and commit the result. CI fails if they drift (`-Check`):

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

Releases are built by GitHub Actions: pushing a `v*` tag runs the full CI, builds the image for amd64 and arm64 on native runners, publishes the multi-arch index (signed with cosign, with SBOM and provenance) and then the chart, pinned to the signed index digest, to GHCR. Actions are pinned by commit SHA and base images by digest; Dependabot (`.github/dependabot.yml`) proposes updates to them and to the NuGet packages.

## Contributing

Contributions are welcome. Open an issue to report a bug or discuss an idea, or send a pull request. Please make sure the build, unit tests, CRD check and chart lint pass first; CI runs the same steps, plus the end-to-end tests.

For how the operator is designed and how the code fits together, see [docs/architecture.md](docs/architecture.md).

## License

Licensed under the [Apache License, Version 2.0](https://www.apache.org/licenses/LICENSE-2.0). See [`LICENSE`](LICENSE).
