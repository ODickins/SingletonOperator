# Singleton operator

A Kubernetes operator that adds one workload kind, **`Singleton`** (`odickins.github.io/v1`, short name `sgl`):

- exactly **one named pod**, and **at most one** at any moment,
- recreated when it fails or is deleted,
- with optional **PersistentVolumeClaims** that can outlive it.

```yaml
apiVersion: odickins.github.io/v1
kind: Singleton
metadata:
  name: uptime-kuma
spec:
  storage:              # optional, up to 16 entries; one claim each
    - name: data        # pod volume name -> claim "uptime-kuma-data"
      size: 2Gi
      mountPath: /app/data
      # storageClassName: fast    # default: cluster default class
      # retainOnDelete: true      # default: true
  # nodeLossRecovery:   # optional, see "Node-loss recovery"
  #   enabled: true
  template:             # a normal PodTemplateSpec
    spec:
      containers:
        - name: uptime-kuma
          image: louislam/uptime-kuma:1
```

```console
$ kubectl get sgl
NAME          PHASE     POD           RESTARTS   AGE
uptime-kuma   Running   uptime-kuma   0          3m
```

See [`examples/uptime-kuma.yaml`](examples/uptime-kuma.yaml) for a complete example with a Service
that selects `odickins.github.io/singleton=uptime-kuma`.

## Why not a StatefulSet with `replicas: 1`?

A StatefulSet looks close, but it is built for ordered, scalable sets, not for "never two":

| | StatefulSet, replicas 1 | Singleton |
|---|---|---|
| Can be scaled to 2 by accident (`kubectl scale`, an HPA, a bad values file) | yes | no: there is no `replicas` field and no `/scale` subresource |
| Pod name | `name-0` | exactly `metadata.name` |
| Template change | RollingUpdate by default; with `podManagementPolicy: Parallel` or `maxUnavailable` tuning it is easy to get it wrong | always Recreate: old pod fully gone before the new one is created |
| Claim lifetime | `volumeClaimTemplates`, retention policy per StatefulSet | one claim, `retainOnDelete` per Singleton, can be flipped later |
| Failed/Succeeded pod | stays until the controller recreates it | deleted, then recreated on the next reconcile |
| Status | replicas counts | `phase`, `podName`, `restartCount`, `lastRestartTime`, `Ready`/`PodScheduled`/`StorageBound` conditions |

A Deployment with `replicas: 1` is worse still: during a rollout or after an eviction it routinely
runs two pods at once (`maxSurge`, a new ReplicaSet while the old pod is still terminating).

### Moving from a StatefulSet

It is not a rename of `kind:`. Change the manifest like this:

| StatefulSet | Singleton |
|---|---|
| `apiVersion: apps/v1`, `kind: StatefulSet` | `apiVersion: odickins.github.io/v1`, `kind: Singleton` |
| `replicas`, `selector`, `serviceName`, `updateStrategy`, `podManagementPolicy` | drop them: always one pod, no selector, Recreate |
| `template` | `template`, unchanged (env, `envFrom`, Secrets, ConfigMaps, probes, affinity all work as usual) |
| `volumeClaimTemplates` | `storage` entries (`name`, `size`, `storageClassName`, `mountPath`) |
| pod `<name>-0`, claims `<template>-<name>-0` | pod `<name>`, claims `<name>-<entry>` |
| Service selecting template labels | same, or `odickins.github.io/singleton: <name>` (only the operator can set that label) |

Existing data: the claim names differ (`data-myapp-0` becomes `myapp-data`). Either copy the data
into the new claim, or hand the old volume over before creating the Singleton:

1. Set the old PersistentVolume's `persistentVolumeReclaimPolicy` to `Retain`, delete the
   StatefulSet and its claim, then remove `spec.claimRef` from the PV so it becomes `Available`.
2. Create the new claim yourself, named `<name>-<entry>`, labelled
   `odickins.github.io/singleton: <name>`, with `spec.volumeName: <the PV>` and the same size and
   class. The label is what marks a claim as the Singleton's: the operator adopts a labelled claim
   (and sets its owner reference per `retainOnDelete`), while an unlabelled claim with that name is
   treated as a conflict and never mounted.

### PodDisruptionBudgets

A PDB on a Singleton's pod (select `odickins.github.io/singleton: <name>`) can only use an integer
`minAvailable`: Kubernetes needs a scale subresource for `maxUnavailable` or percentages, and a
Singleton has none on purpose. With one pod:

- `minAvailable: 1` blocks every voluntary eviction, so `kubectl drain` stops at this pod until
  you delete it by hand. Use it when you want a person to choose when the downtime happens.
- No PDB (or `minAvailable: 0`): a drain evicts the pod, and the operator recreates it on another
  node once the old one is gone. One pod always means a short outage.

PDBs never affect the operator itself: Recreate, failure replacement and node-loss recovery use
delete, not eviction.

## The at-most-one guarantee, and its limit

The operator never generates pod names. The pod is always called `metadata.name`, and the API server
refuses a second object with the same name in a namespace. On top of that, the reconciler follows
these rules (all in the pure `Decide` function in `src/Operator.Core`, unit-tested exhaustively):

1. If the pod object exists and has a `deletionTimestamp`, **do nothing and wait**. Never create a
   replacement while the old object exists. Never force-delete, unless the Singleton opted into
   [node-loss recovery](#node-loss-recovery-opt-in) and the pod's node is lost.
2. A pod in phase `Failed`/`Succeeded` is deleted; the replacement is created on a later reconcile,
   once the old object is gone. Containers that crash are restarted in place by the kubelet
   (`restartPolicy: Always`, with its own CrashLoopBackOff); a *pod* only fails as a whole on
   eviction, `activeDeadlineSeconds`, kubelet admission rejection (e.g. `OutOfcpu`) or node
   shutdown. If that keeps happening soon after the pod starts, replacements follow an exponential
   back-off (first at once, then 10 s, 20 s, 40 s ... up to 5 min). A pod that runs for 10 minutes
   resets it, and so does a spec change. `status.consecutiveFailures` and `status.backoffUntil`
   show it.
3. A pod built from an outdated spec (`odickins.github.io/template-hash` differs) is deleted first; the new one
   is created only after the old one is fully gone (Recreate).
4. A `409 Conflict` on create means "already exists": requeue and look again.
5. Deletes carry a UID precondition, so a newer pod is never deleted by mistake.
6. Only the leader replica (holder of a `Lease`) starts reconciles. A deposed leader may still
   finish one that was already running; that is safe because of rules 1-5: the fixed name makes a
   second create fail with 409, and a UID-guarded delete cannot hit the wrong pod.
7. A pod counts as the Singleton's only if it carries both the `odickins.github.io/singleton=<name>` label and
   a controller owner reference to the Singleton's UID. A ValidatingAdmissionPolicy lets only the
   operator's ServiceAccount create such pods, add/change/remove that label, add Singleton owner
   references, change the template hash or the pod's containers in place; only the garbage
   collector may detach a pod from its Singleton. So nothing else can pose as the Singleton's pod
   (or receive its Service traffic) or hide a stale pod from the operator. Ephemeral debug
   containers (`kubectl debug`, the `pods/ephemeralcontainers` subresource) are deliberately not
   blocked; restrict that subresource with RBAC if you need to.

**The limit.** If the node running the pod is lost (powered off, partitioned), the kubelet can no
longer confirm that the containers stopped. Kubernetes marks the pod `Terminating`, and it **stays
Terminating until the Node object is removed or a human force-deletes the pod**. The operator
deliberately waits: the old process may still be running and writing to the volume, and starting a
second one is exactly what a Singleton exists to prevent. To recover once you know the node is
really dead:

```console
kubectl delete node <node>                                     # preferred: GC deletes its pods
# or, if you are certain the old process is gone:
kubectl delete pod <name> -n <ns> --grace-period=0 --force
```

Kubernetes' [non-graceful node shutdown](https://kubernetes.io/docs/concepts/cluster-administration/node-shutdown/#non-graceful-node-shutdown)
taint (`node.kubernetes.io/out-of-service`) automates the same decision if your platform can fence nodes.

While it waits, the Singleton's `Ready` condition has reason `NodeLost` and names the node.

### Node-loss recovery (opt-in)

If you would rather have the workload back quickly than be certain only one copy ever runs, let
the operator make that decision:

```yaml
spec:
  nodeLossRecovery:
    enabled: true        # unset: the chart default (nodeLossRecovery.enabledByDefault, false)
    timeoutSeconds: 120  # unset: the chart default (nodeLossRecovery.timeoutSeconds, 300)
```

When the pod's node has reported `Ready=Unknown` for `timeoutSeconds` (the kubelet stopped
talking to the API server; counted from the later of that and the pod's creation), the operator
force-deletes the pod (grace period 0, guarded by the pod's UID) and the normal path creates the
replacement on a healthy node. It emits a `NodeLost` warning event and counts a restart. A node that reports
`Ready=False` still has a working kubelet, so it is not considered lost.

What you accept by turning it on:

- **Two copies can briefly run at once.** A node that is only partitioned (not dead) keeps
  running the old container until its kubelet reconnects and sees the pod is gone.
- **Storage may not follow quickly.** A `ReadWriteOnce` volume stays attached to the lost node:
  the replacement waits in `ContainerCreating` (Multi-Attach error) until Kubernetes force-detaches
  it, about 6 minutes by default, or at once if the node gets the `node.kubernetes.io/out-of-service`
  taint. Node-local volumes (local-path, hostPath) cannot move at all, so the replacement stays
  Pending until the node returns.
- Kubernetes notices a lost node after its `node-monitor-grace-period` (about 50 s), so recovery
  takes roughly that plus `timeoutSeconds`. The loss time comes from the controller-manager's
  clock and is compared with the operator's; keep node clocks in sync (NTP).
- Deleting the Node object needs no opt-in: Kubernetes' pod garbage collector removes pods bound
  to a nonexistent node by itself, and the operator then recreates the pod.

The chart sets the defaults for every Singleton that does not say otherwise:

```console
helm upgrade --install singleton-operator charts/singleton-operator ... \
  --set nodeLossRecovery.enabledByDefault=true --set nodeLossRecovery.timeoutSeconds=120
```

Set `spec.nodeLossRecovery.enabled: false` on a Singleton that must never be force-deleted, even
when the default is on.

## Install

The Helm chart is the only install path. It installs the CRD, RBAC, the operator Deployment and the
admission policies:

```console
helm upgrade --install singleton-operator ./charts/singleton-operator \
  --namespace singleton-system --create-namespace \
  --set image.repository=<registry>/singleton-operator --set image.tag=0.1.0
# or, from a published chart:
# helm upgrade --install singleton-operator oci://ghcr.io/<owner>/charts/singleton-operator --version 0.1.0 ...
```

Requirements: Kubernetes 1.30+ (ValidatingAdmissionPolicy v1), Helm 3.8+ or 4.

Main values (full list and schema: [`values.yaml`](charts/singleton-operator/values.yaml),
[`values.schema.json`](charts/singleton-operator/values.schema.json)):

| Value | Default | |
|---|---|---|
| `image.repository` / `image.tag` / `image.digest` | **required** / appVersion / — | where to pull the operator from; prefer a digest in production |
| `replicaCount` | `2` | one leader, the rest on standby |
| `podAntiAffinity` | `soft` | `hard` requires one node per replica |
| `crds.install` | `true` | install/upgrade the CRD with the release |
| `admissionPolicy.enabled` | `true` | ValidatingAdmissionPolicies (see above) |
| `podDisruptionBudget.enabled` | `true` | `maxUnavailable: 1` |
| `metrics.serviceMonitor.enabled` | `false` | Prometheus Operator ServiceMonitor |
| `rbac.aggregateToUserRoles` | `true` | namespace `admin`/`edit` users may manage Singletons, `view` may read them |
| `nodeLossRecovery.enabledByDefault` | `false` | force-delete and recreate pods of lost nodes for Singletons that do not set `spec.nodeLossRecovery.enabled` |
| `nodeLossRecovery.timeoutSeconds` | `300` | default for `spec.nodeLossRecovery.timeoutSeconds` |
| `logLevel` | `Information` | |

### Upgrading the operator

Upgrading the image does **not** restart Singleton pods. The `odickins.github.io/template-hash` covers only
what you wrote that reaches the pod (`spec.template` and each storage entry's `name` and
`mountPath`), canonicalised, not what the operator injects; a unit test pins the hash so an accidental change fails CI. If a new
version injects something differently, it reaches each pod the next time that pod is recreated.

`helm rollback` works like an upgrade: it re-applies the older CRD and Deployment, and never
deletes the CRD.

### One release per cluster

The CRD and the admission policies are cluster-wide, and the operator watches all namespaces.
Install **one** release per cluster. A second release with `crds.install=false` would reconcile the
same Singletons, and each release's pod policy only exempts its own ServiceAccount, so the two
would fight. Renaming the release or moving its namespace changes the Lease and the exempted
ServiceAccount: uninstall the old release first (the CRD and Singletons stay), then install the new.

`rbac.create=false` drops both the ClusterRole/Binding and the leader-election Role/Binding: grant
the rules in [`files/clusterrole-rules.yaml`](charts/singleton-operator/files/clusterrole-rules.yaml)
plus get/list/watch/create/update/patch on `coordination.k8s.io/leases` in the release namespace.
The aggregated user roles are controlled separately by `rbac.aggregateToUserRoles`.

### CRD upgrades and uninstall

- The CRD is rendered from `templates/` (not `crds/`), so **`helm upgrade` applies CRD changes**.
  Helm never upgrades anything in `crds/`.
- It is annotated `helm.sh/resource-policy: keep`, so **`helm uninstall` never deletes the CRD**,
  and therefore never deletes your Singletons, their pods or their claims. The operator goes away;
  existing pods keep running unmanaged until you reinstall, which picks them up again.
- To remove everything for good: `kubectl delete crd singletons.odickins.github.io` (this deletes every
  Singleton and, through owner references, their pods; retained claims stay).
- `crds.install=false` leaves the CRD to you (for example GitOps with a separate CRD release).

### Pod template and storage

The embedded pod template schema matches the Kubernetes API version of the KubernetesClient
package the operator is built with (see `Directory.Packages.props`). Pod fields newer than that
are pruned by the API server, and `kubectl` reports them as unknown fields when you apply.
Resource quantities accept numbers and strings (`cpu: 1`, `memory: 64Mi`) as in a Pod.

Each `spec.storage` entry becomes one `ReadWriteOnce` claim, `<singleton>-<name>`, mounted at its
`mountPath` into every container and init container. Entries are keyed by `name` and every
`mountPath` must be unique. For anything else (existing claims, ConfigMaps, Secrets, `emptyDir`)
use ordinary `volumes`/`volumeMounts` in the template.

A claim is created once and never edited. Changing an entry's `size` or `storageClassName`
later neither resizes the claim nor restarts the pod. When the spec asks for more than the claim
requests, or names a different class, the `StorageBound` condition switches to reason
`ClaimSpecDiffers` and says what differs (a claim grown by hand beyond the spec is fine). To grow a volume, use a storage class with
`allowVolumeExpansion` and edit the claim directly. Changing a `mountPath`, renaming an entry
(which means a new, empty claim) or adding/removing entries recreates the pod; reordering them
does not. A removed entry's claim is no longer managed: it keeps whatever owner reference it had,
so a claim whose entry had `retainOnDelete: false` is still deleted with the Singleton. Set
`retainOnDelete: true` before removing an entry to keep its claim. Mount paths must be absolute,
without a trailing slash, and unique, and an entry's `name` must not match a volume in
`template.spec.volumes` (the admission policy rejects both).

### Deleting a Singleton

Owner references hand cleanup to the garbage collector: the pod is always deleted. The claim is
deleted only when its entry has `retainOnDelete: false`; by default it is kept and reused if a
Singleton with the same name and entry is created again. Changing `retainOnDelete` on a live Singleton
adds or removes the claim's owner reference accordingly.

## Security

- **Blast radius.** A cluster-wide pod controller can create pods in every namespace, with any
  ServiceAccount and any security settings the namespace's Pod Security Admission level allows,
  and can read every pod spec (including literal `env` values). Treat the operator's
  ServiceAccount token like a cluster-admin credential: keep `singleton-system` locked down, enforce
  Pod Security Admission (`restricted` or `baseline`) on application namespaces, and do not mount
  secrets as literal env values. Besides its own objects it can only `get` Nodes (to detect a lost
  node); it cannot read Secrets, ConfigMaps or anything else.
- **Who may create Singletons** is ordinary RBAC on `singletons.odickins.github.io`; by default it is
  aggregated into the built-in `admin`/`edit` roles. A user who may create a Singleton can run
  whatever pod they could have created directly (Pod Security Admission still applies, because
  pods are admitted like any other).
- The operator's own pod satisfies the `restricted` Pod Security profile: non-root (UID 1654),
  read-only root filesystem, all capabilities dropped, no privilege escalation, seccomp
  `RuntimeDefault`, distroless base image.
- Releases built by `.github/workflows/release.yml` carry SBOM and provenance attestations and a
  keyless cosign signature; pin `image.digest` in production.

## Metrics

`/metrics` on port 8080 (Service `<release>-metrics`, optional ServiceMonitor):

| Metric | |
|---|---|
| `singleton_phase{phase}` | Singletons by status phase (leader only; standbys and former leaders report 0) |
| `singleton_pod_restarts_total` | pods the operator replaced |
| `singleton_reconcile_total{action,outcome}` | reconciles by decided action and outcome (`Applied`, `AlreadyChanged`, `Rejected`, `Error`) |
| KubeOps and process metrics | queue depth, reconcile durations, watch reconnects, CPU, memory |

Example alerts: `singleton_phase{phase="Failed"} > 0`, `increase(singleton_pod_restarts_total[1h]) > 3`.

## Status

| Field | |
|---|---|
| `phase` | `Pending` (being created), `Running`, `Restarting` (replacing a pod), `Terminating` (old pod still shutting down), `Failed` (name clash or rejected by the API server; see the `Ready` condition) |
| `podName`, `restartCount`, `lastRestartTime` | `restartCount` counts pods the operator replaced, not container restarts inside a pod (those are in the pod's own status) |
| `consecutiveFailures`, `backoffUntil`, `backoffTemplateHash` | restart back-off: pod failures in a row, the earliest time the next replacement is created, and the spec they apply to |
| `observedGeneration` | |
| `conditions` | `Ready`, `PodScheduled`, `StorageBound` |

Events (`kubectl describe sgl <name>`): `ClaimCreated`, `PodCreated`, `PodRestarted`, `PodDeleted`,
`BackOff`, `NodeLost`, `ClaimOwned`/`ClaimReleased`, `Rejected`, `ReconcileFailed`.

The operator never gives up on a Singleton: API errors are retried every 30 s, and anything else
(e.g. a spec the API server rejects) sets `phase: Failed` with the reason in the `Ready` condition
and is retried as well. `/healthz` fails if the leader has Singletons but has not reconciled any
of them for 15 minutes, so a stuck reconcile loop gets the pod restarted and leadership handed over.

## Design

```
src/Operator.Core     pure logic: CRD types, C# unions, Decide, pod/claim builders, status
src/Operator          KubeOps host: controller (observe → Decide → execute → requeue),
                      Pod/PVC watcher, probe + metrics endpoint
tests/Operator.Core.Tests   xUnit + FluentAssertions
build/                CrdGen (CRD + RBAC from the C# types) and PowerShell build scripts
charts/singleton-operator   the Helm chart
test/e2e.ps1          end-to-end tests on kind
```

The observed world and the decision are closed sets, modelled as C# 15 unions:

```csharp
public union PodState(NoPod, PodTerminating, PodFailed, PodRunning, PodDrifted, PodForeign);
public union PvcState(PvcNotRequired, PvcMissing, PvcPending, PvcBound, PvcTerminating, PvcForeign);
public union ReconcileAction(CreatePvc, SetPvcOwnership, CreatePod, DeletePod, Wait, UpdateStatus);

public static ReconcileAction Decide(V1Singleton singleton, PodState pod, PvcState pvc);
```

`Decide` matches exhaustively with no default arm; adding a case to any union is a compile error
(CS8509 under warnings-as-errors) until every switch handles it. The controller only observes,
calls `Decide`, executes the one action and requeues. Compared with the original sketch, two cases
were added: `PodForeign`/`PvcForeign` (an object with the expected name that this Singleton does
not own is never touched; the Singleton reports `Failed` with a `PodNameConflict` or `ClaimNameConflict` reason on its `Ready` condition) and
`SetPvcOwnership` (honour a changed `retainOnDelete`).

KubeOps only watches the primary resource, so `OwnedResourceWatcher` watches pods and claims
labelled `odickins.github.io/singleton` and requeues their Singleton immediately.

### Image

Native AOT, on `mcr.microsoft.com/dotnet/runtime-deps:11.0-resolute-chiseled` (distroless: no
shell, no package manager), running as UID 1654. The operator has no ASP.NET dependency; a small
`HttpListener` serves `/healthz`, `/readyz` and `/metrics` on port 8080. It starts in well under a
second and idles at a few tens of MB.

KubernetesClient and KubeOps serialise with reflection, so those assemblies are kept whole by
`src/Operator/TrimmerRoots.xml` (that is most of the binary). The third-party AOT analysis
summaries (IL2104/IL3053) are suppressed; any trim/AOT warning in this repository's own code fails
the build. The e2e suite runs against the AOT image.

`build/build-image.ps1 -Alpine` builds a musl variant on `runtime-deps:11.0-alpine` instead
(smaller base, but it has a shell).

## Development

Requires the .NET 11 SDK, PowerShell 7, Docker, Helm, kind, kubectl and kubeconform.

```powershell
dotnet build                         # warnings are errors
dotnet test
./build/generate-crds.ps1            # regenerate the chart's CRD + ClusterRole rules from the C# types
./build/generate-crds.ps1 -Check     # CI: fail if the chart is out of date
./build/lint-chart.ps1               # helm lint --strict + kubeconform for several value sets
./build/build-image.ps1 -Image <registry>/singleton-operator -Tag 0.1.0 [-Push]
./test/e2e.ps1                       # kind: build, load, helm install, run the e2e checks
```

The scripts find an SDK matching `global.json` on `PATH`, in `$env:DOTNET_ROOT` or in `~/.dotnet`.

The e2e suite covers: one pod + bound PVC; a deleted pod comes back; a template change recreates
the pod with no overlap (the replacement appears only after the old pod's DELETED watch event,
and after its full grace period); `kubectl scale` fails; both admission policies; leader failover;
Singleton deletion with and without `retainOnDelete`; `helm upgrade` applying a CRD change; and
`helm uninstall` leaving the CRD and existing Singletons in place.
