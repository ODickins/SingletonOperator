# Declaring a Singleton

← Back to [Getting started](../README.md#getting-started)

A Singleton is declared in YAML, like any other workload: a pod `template`, plus optional `storage` for the pod's persistent volumes. There are no `replicas`, `selector` or `serviceName`.

## The smallest Singleton

```yaml
apiVersion: odickins.github.io/v1
kind: Singleton
metadata:
  name: my-service
spec:
  template:
    spec:
      containers:
        - name: my-service
          image: registry.example.com/my-service:1.0
```

```powershell
kubectl apply -f my-service.yaml
```

```powershell
kubectl get sgl my-service
```

This runs one pod called `my-service`. It is recreated if it fails or is deleted, and there is never more than one.

## The structure

```yaml
apiVersion: odickins.github.io/v1
kind: Singleton
metadata:
  name: my-service                # also the pod's name; at most 63 characters
spec:
  template:                       # required: a normal pod template
    metadata:
      labels: {}                  # your labels and annotations, copied to the pod
    spec: {}                      # a normal pod spec
  storage: []                     # optional: the pod's persistent storage
  nodeLossRecovery: {}            # optional: opt in to recovery from a lost node
  suspend: false                  # optional: true stops the pod and keeps everything else
```

### `spec.template`

A standard Kubernetes pod template: containers, probes, resources, environment, scheduling and so on. Anything a Deployment or StatefulSet template accepts works here, with two rules:

- `restartPolicy` must be `Always` or left out. The operator always sets it to `Always`, so the kubelet restarts crashed containers in place.
- Don't declare a volume in `template.spec.volumes` with the same name as a `storage` entry: the operator adds that volume itself.

#### Which pod fields, and server-side apply

The CRD describes the pod template field by field, as the Kubernetes version the operator is built against defines it (the KubernetesClient package; `kubectl explain singleton.spec.template` names the version). A pod field added in a later Kubernetes version is not accepted. A client using strict field validation (the `kubectl apply` default) and any server-side apply (`kubectl apply --server-side`, Argo CD and Flux with server-side apply, at any validation level) gets an error (`unknown field`, or `field not declared in schema`). A client using `--validate=warn` has the field dropped with a warning, and one using `--validate=false` has it dropped silently. The CRD does not keep unknown pod fields on purpose: the operator reads the template into that same model, so a kept field would still never reach the pod, and nothing would say so. A newer field becomes usable with the operator release that updates the package.

Lists in the template merge under server-side apply (`kubectl apply --server-side`, Argo CD and Flux with server-side apply) exactly as they do in a Deployment, using the markers upstream Kubernetes puts on the pod types: `containers`, `initContainers`, `volumes`, `imagePullSecrets` and the like merge by `name`, `env` by `name`, `ports` by `containerPort` and `protocol`, `volumeMounts` by `mountPath`, `volumeDevices` by `devicePath`, `topologySpreadConstraints` by `topologyKey` and `whenUnsatisfiable`, and lists such as `command`, `args` and `tolerations` are replaced as a whole. So two field managers can each own their own containers or environment variables. As in any such list, the keys must be unique: a Singleton with two `env` entries of the same name, or two `ports` with the same `containerPort` and `protocol`, is refused (a Deployment accepts the duplicate `env` entry, but server-side apply cannot handle it there either). The API server fills in `protocol: TCP` on a port without one, as it does for a pod, and `name: ""` on an `imagePullSecrets` entry without one.

### `spec.storage`

The pod's persistent storage (up to 16 entries). For each entry the operator:

1. creates a PersistentVolumeClaim named `<singleton>-<name>` (for example `my-service-data`), before the pod starts,
2. adds a pod volume called `name` that refers to that claim,
3. mounts it at `mountPath` in every container and init container of the pod.

```yaml
spec:
  storage:
    - name: data                  # pod volume "data", claim my-service-data
      size: 2Gi
      mountPath: /var/lib/my-service
```

| Field | Required | Notes |
|---|---|---|
| `name` | yes | Name of the pod volume, and the claim's name suffix. Unique within the list. |
| `size` | yes | Size of the claim, e.g. `2Gi`. |
| `mountPath` | yes | Where the volume is mounted, in every container and init container. Unique within the list. See [Mounts](#mounts). |
| `retainOnDelete` | no | `true` (default) keeps the claim and its data when the Singleton is deleted; `false` deletes the claim with it. See [Retention](#retention). |
| `storageClassName` | no | Defaults to the cluster's default class. |
| `accessModes` | no | Defaults to `[ReadWriteOncePod]`. See [Access modes](#access-modes). |
| `volumeMode` | no | `Filesystem` (default) or `Block`. See [Mounts](#mounts). |
| `claimName` | no | Use this claim name instead of `<singleton>-<name>`. See [Moving from a StatefulSet](#moving-from-a-statefulset). |
| `labels` / `annotations` | no | Set on the claim when it is created. |

`size`, `storageClassName`, `accessModes`, `volumeMode`, `labels` and `annotations` are only used when the claim is created. The operator never edits the claim afterwards, so changing the size or class later does not resize or move the claim. The `StorageBound` condition reports the difference (`ClaimSpecDiffers`).

#### Mounts

The volume is mounted at `mountPath` in every container and init container (ephemeral debug containers are not part of the template and get nothing). With `volumeMode: Block` the claim is a raw block device: instead of a `volumeMounts` entry, each container gets a `volumeDevices` entry with `devicePath` set to `mountPath`, for example `/dev/xvdb`.

In each container and init container:

- Your own `volumeMounts` entry for the `storage` entry's volume at `mountPath` (for `volumeMode: Block`, a `volumeDevices` entry with that `devicePath`) is kept as written, so its `subPath`, `subPathExpr`, `readOnly`, `mountPropagation` and `recursiveReadOnly` apply. If there are two (`/data` and `/data/`), only the first is kept.
- Otherwise the operator adds a plain one.
- Any other `volumeMounts` or `volumeDevices` entry at `mountPath` (another volume, or the entry's volume in the list that does not suit its volume mode) is removed, because Kubernetes refuses two mounts at one path. `/data` and `/data/` count as the same path.
- Your mounts of the entry's volume at other paths stay, for example to mount part of the claim elsewhere with `subPath`. They must suit the volume mode: Kubernetes refuses a pod that mounts a `Block` claim with `volumeMounts`, or a `Filesystem` claim with `volumeDevices`, and the Singleton then reports `Rejected`.

For example, a backup sidecar can mount the volume at `mountPath` with `readOnly: true`, and only that container's mount is read-only. That is the only way to restrict a container: a read-only mount at another path is an extra mount, and the container can still write through the one at `mountPath`. A kept mount is part of the template, so changing it (say its `subPath`) recreates the pod.

Changing `name`, `mountPath`, `volumeMode` or `claimName` changes what the pod mounts, so the pod is recreated.

#### Retention

Each entry decides for its own claim what happens when the Singleton is deleted:

- `retainOnDelete: true` (or unset): the claim, and your data, are kept. A new Singleton with the same name and the same `storage` entry takes it back, data included. Delete it by hand when you no longer need it.
- `retainOnDelete: false`: the claim has an owner reference to the Singleton, so Kubernetes deletes it with the Singleton.

You can change `retainOnDelete` at any time; the operator adds or removes the claim's owner reference without restarting the pod. A claim whose entry you remove (or rename, or point elsewhere with `claimName`) is always kept: the operator removes its owner reference, because the setting that asked for deletion is gone. The `ClaimOwnership` condition reports whether every claim's owner references match; if the API server refuses a change, it says which claim and what that means (reason `Rejected`), and the pod keeps running.

#### Access modes

A claim the operator creates without `accessModes` gets `[ReadWriteOncePod]`. With it, Kubernetes refuses to start any second pod that mounts the claim, on any node: a debug pod, a backup job, or another workload pointed at `my-service-data` stays `Pending` (or, if it has a higher priority, preempts the Singleton's pod) instead of writing to the live data. `ReadWriteOnce` only keeps pods on *other* nodes out; a second pod on the same node can mount it. This is a second safeguard below the operator, which already never runs two Singleton pods at once. It works through the scheduler, so it does not stop a copy still running on a node that has lost contact with the cluster; see [Recovering from a lost node](../README.md#recovering-from-a-lost-node-opt-in) for that.

`ReadWriteOncePod` needs storage that supports it: a CSI driver (most current ones do), or a pre-provisioned PersistentVolume that lists `ReadWriteOncePod` in its own `accessModes`. With storage that does not, the claim stays `Pending`: the claim's events usually say why (for example `ProvisioningFailed`), and the Singleton's `StorageBound` condition (`ClaimPending`) points here. To use `ReadWriteOnce` instead:

1. Set `accessModes: [ReadWriteOnce]` on the `storage` entry.
2. Recreate the claim, because Kubernetes does not let a claim's access modes change. A claim that never bound holds no data: set `spec.suspend: true`, wait for the pod to go, `kubectl delete pvc <claim>`, then remove `spec.suspend`. The operator creates the claim again with the new access modes.

A claim the operator did not create (taken over with `claimName`, or made by hand and labelled for the Singleton) keeps the access modes it was created with (a StatefulSet's claim usually has `[ReadWriteOnce]`). For an entry without `accessModes`, the operator reports a claim whose access modes are not `[ReadWriteOncePod]` as `ClaimSpecDiffers` (`accessModes default to [ReadWriteOncePod] but the claim has [ReadWriteOnce].`); the pod still runs. Set `accessModes` on the entry to the claim's access modes to accept them.

### `spec.nodeLossRecovery`

Opt in to recovery when the pod's node stops responding. It is off unless your cluster administrator turned it on for every Singleton in the Helm chart. Read [Recovering from a lost node](../README.md#recovering-from-a-lost-node-opt-in) before you turn it on: it can lead to two copies of your pod running at once.

```yaml
spec:
  nodeLossRecovery:
    # Opt in. Once Kubernetes has evicted the pod from an unreachable node, force-delete it so a
    # replacement can start on a healthy node. Accepts that the old copy may still be running if
    # the node is only cut off from the network, not dead. Leave unset to use the cluster default.
    enabled: true
    # Optional. Seconds to wait after the evicted pod's deletion deadline (deletionTimestamp, which
    # already includes terminationGracePeriodSeconds) before force-deleting it, and never sooner than
    # this long after the loss or the eviction itself (for a pod deleted without an eviction, after an
    # eviction from this loss was due; see the README). 0-86400. Default 60.
    timeoutSeconds: 60
```

Set `enabled: false` to opt out explicitly, so the Singleton keeps waiting for a human even if the cluster default changes.

### `spec.suspend`

Stop the workload without removing the Singleton. Leave it out, or set `false`, and the pod runs (the default). Set `true` and the pod is stopped. See [Stopping and starting](#stopping-and-starting).

## A full example

A service with a 2Gi data volume, probes, and a Service in front of it:

```yaml
apiVersion: odickins.github.io/v1
kind: Singleton
metadata:
  name: my-service
spec:
  nodeLossRecovery:
    enabled: false                     # opt out: never force-delete; wait for a human if the node is lost
  storage:
    - name: data                       # claim: my-service-data
      size: 2Gi
      mountPath: /var/lib/my-service   # in every container
      retainOnDelete: true             # the default: keep the claim when the Singleton is deleted
      accessModes: [ReadWriteOncePod]  # the default: no second pod may mount the claim (see Access modes)
  template:
    metadata:
      labels:
        app.kubernetes.io/name: my-service
    spec:
      terminationGracePeriodSeconds: 30  # time to shut down cleanly
      containers:
        - name: my-service
          image: registry.example.com/my-service:1.0
          ports:
            - name: http
              containerPort: 8080
          readinessProbe:
            httpGet:
              path: /healthz
              port: http
          resources:
            requests:
              cpu: 50m
              memory: 128Mi
            limits:
              memory: 512Mi
---
apiVersion: v1
kind: Service
metadata:
  name: my-service
spec:
  selector:
    odickins.github.io/singleton: my-service
  ports:
    - name: http
      port: 80
      targetPort: http
```

The operator labels the pod `odickins.github.io/singleton: <singleton name>`, so a Service can select it with that label. Your own template labels work as well.

A complete working example is in [`examples/uptime-kuma.yaml`](../examples/uptime-kuma.yaml).

## Changing a Singleton

| You change | What happens |
|---|---|
| `spec.template` (image, env, resources, ...) | The pod is recreated: the old one is deleted, and the new one starts once it is gone. There is never an overlap. |
| A `storage` entry's `name` or `claimName` | The pod is recreated, pointing at the new claim. The old claim is kept. |
| A `storage` entry's `mountPath` or `volumeMode` | The pod is recreated with the new mount. (`volumeMode` cannot change on an existing claim; `StorageBound` reports the difference.) |
| A `storage` entry's size, class or access modes | Nothing happens to the existing claim; `StorageBound` reports the difference. To apply new access modes, recreate the claim (see [Access modes](#access-modes)). |
| A `storage` entry's `retainOnDelete` | That claim's owner reference is updated. The pod is not restarted. If the API server refuses the change, the `ClaimOwnership` condition says so (reason `Rejected`) and the pod keeps running. |
| `nodeLossRecovery` | Takes effect on the next reconcile. The pod is not restarted. |
| `suspend` | `true` stops the pod; `false` (or removing it) starts it again. See below. |

## Stopping and starting

To stop a Singleton's pod without deleting the Singleton, its claims or its data, set `spec.suspend: true`:

```powershell
kubectl patch sgl my-service --type=merge -p '{"spec":{"suspend":true}}'
```

To start it again, set it back to `false` (or remove the field):

```powershell
kubectl patch sgl my-service --type=merge -p '{"spec":{"suspend":false}}'
```

While suspended:

- The pod is deleted gracefully, with its own `terminationGracePeriodSeconds`, and no new pod is created. A `PodDeleted` event says the pod was stopped because the Singleton is suspended.
- The `POD` column is cleared at once. Once the pod is gone, `status.phase` is `Suspended` and `Ready` is `False` with reason `Suspended`. If the spec has an error (for example a claim the Singleton does not own), the phase is `Failed` instead, so the error stays visible.
- Claims and their data are kept, and `retainOnDelete` still applies to them. A claim that does not exist yet is created when the Singleton is started again.
- Changes to `spec.template` are taken up when the Singleton is started again.
- If the pod's node is lost, node-loss handling works as usual, but the pod is not recreated.

Starting again creates the pod as usual. It does not count as a restart (`restartCount` is unchanged), and any crash-loop back-off was cleared by the suspend, so the pod starts at once.

If you manage Singletons with GitOps (Argo CD, Flux), set `suspend` in the source manifest: a sync that applies the manifest without it starts the pod again.

## Moving from a StatefulSet

Copy the StatefulSet's `template`, drop `replicas`, `selector`, `serviceName` and `podManagementPolicy`, and turn each `volumeClaimTemplates` entry into a `storage` entry: `metadata.name` becomes `name`, `spec.resources.requests.storage` becomes `size`, `spec.accessModes` becomes `accessModes`, and the `volumeMounts` entry for it in the template becomes the entry's `mountPath` (remove it from the template, or leave it: a mount of the entry's volume at that path is kept as written, `subPath` included). The StatefulSet's `persistentVolumeClaimRetentionPolicy.whenDeleted: Delete` becomes `retainOnDelete: false` on each entry.

To keep the StatefulSet's data, take over its claim:

1. Delete the StatefulSet with `--cascade=orphan`, then delete its pod, so nothing uses the claim any more.

   > **Warning:** without `--cascade=orphan`, a StatefulSet with `persistentVolumeClaimRetentionPolicy.whenDeleted: Delete` deletes its claims, and your data, with it.

2. Check that nothing owns the claim any more. This must print nothing:

   ```powershell
   kubectl get pvc data-web-0 -o jsonpath='{.metadata.ownerReferences}'
   ```

   The operator refuses a claim that something other than a Singleton owns (`ClaimOwnedElsewhere`), because deleting that owner would delete the claim. It does not remove the owner reference for you.

3. Set `claimName` on the `storage` entry to the existing claim, for example `data-web-0`.
4. Label the claim so the operator may take it over:

   ```powershell
   kubectl label pvc data-web-0 odickins.github.io/singleton=my-service
   ```

5. Apply the Singleton.

Until the claim is labelled, the Singleton reports `ClaimNameConflict` and does not start the pod. While another pod still uses the claim (for example the StatefulSet's pod, still terminating), it reports `ClaimInUse` and starts its pod once that pod is gone. If the operator cannot list the pods in the namespace, it cannot tell whether the claim is free, so it reports `ClaimUsersUnknown` with the error and waits rather than starting the pod.

A claim labelled for another Singleton cannot be relabelled for this one in one step: the admission policy denies it. Remove the label once the other Singleton no longer uses the claim, then add the new one; this Singleton still waits until no other pod uses the claim.

## Next

- [Status and metrics](../README.md#status-and-metrics): how to see what the Singleton is doing.
- [The at-most-one guarantee](../README.md#the-at-most-one-guarantee): what the operator promises, and how.
