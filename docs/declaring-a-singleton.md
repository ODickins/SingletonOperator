# Declaring a Singleton

← Back to [Getting started](../README.md#getting-started)

A Singleton is declared in YAML, like any other workload. If you know a StatefulSet, it will look familiar: there is a pod `template`, but no `replicas`, `selector` or `serviceName`. Storage is declared with `volumeClaims`: the claims for that one pod. A StatefulSet has `volumeClaimTemplates` because each entry is stamped out once per replica; a Singleton has a single pod, so there is nothing to template, and each entry *is* the claim.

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
  volumeClaims: []                # optional: the pod's persistent storage
  nodeLossRecovery: {}            # optional: opt in to recovery from a lost node
  suspend: false                  # optional: true stops the pod and keeps everything else
  persistentVolumeClaimRetentionPolicy:
    whenDeleted: Retain           # optional: Retain (default) or Delete
```

### `spec.template`

A standard Kubernetes pod template: containers, probes, resources, environment, scheduling and so on. Anything a Deployment or StatefulSet template accepts works here, with two rules:

- `restartPolicy` must be `Always` or left out. The operator always sets it to `Always`, so the kubelet restarts crashed containers in place.
- Don't declare a volume in `template.spec.volumes` with the same name as a `volumeClaims` entry: the operator adds that volume itself.

### `spec.volumeClaims`

The pod's persistent storage (up to 16 entries). Each entry is written like an entry of a StatefulSet's `volumeClaimTemplates`, but it describes one claim, not a template. For each entry the operator:

1. creates a PersistentVolumeClaim named `<singleton>-<metadata.name>` (for example `my-service-data`), before the pod starts,
2. adds a pod volume called `metadata.name` that refers to that claim.

You mount it yourself with `volumeMounts` in the container, using `metadata.name`.

| Field | Required | Notes |
|---|---|---|
| `metadata.name` | yes | Name of the pod volume, and the claim's name suffix. |
| `metadata.labels` / `metadata.annotations` | no | Set on the claim when it is created. |
| `spec.resources.requests.storage` | yes | Size, e.g. `2Gi`. |
| `spec.accessModes` | no | Defaults to `[ReadWriteOnce]`. |
| `spec.storageClassName` | no | Defaults to the cluster's default class. |
| `spec.volumeMode` | no | `Filesystem` (default) or `Block`. |
| `claimName` | no | Use this claim name instead of `<singleton>-<metadata.name>`. See [Moving from a StatefulSet](#moving-from-a-statefulset). |

The entry is only used when the claim is created. The operator never edits the claim afterwards, so changing the size or class later does not resize or move the claim. The `StorageBound` condition reports the difference (`ClaimSpecDiffers`).

### `spec.persistentVolumeClaimRetentionPolicy`

What happens to the claims when the Singleton is deleted:

- `whenDeleted: Retain` (default): the claims, and your data, are kept. A new Singleton with the same name (and the same `volumeClaims` entries) takes them back, data included. Delete them by hand when you no longer need them.
- `whenDeleted: Delete`: the claims are deleted with the Singleton.

`whenScaled` is accepted so a StatefulSet's policy can be pasted in, but it has no effect: a Singleton never scales.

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
    # already includes terminationGracePeriodSeconds) before force-deleting it. 0-86400. Default 60.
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
  persistentVolumeClaimRetentionPolicy:
    whenDeleted: Retain
  volumeClaims:
    - metadata:
        name: data                       # claim: my-service-data
      spec:
        accessModes: [ReadWriteOnce]
        resources:
          requests:
            storage: 2Gi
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
          volumeMounts:
            - name: data                 # the volumeClaims entry's metadata.name
              mountPath: /var/lib/my-service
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
| A `volumeClaims` entry's `metadata.name` or `claimName` | The pod is recreated, pointing at the new claim. |
| A `volumeClaims` entry's size, class or access modes | Nothing happens to the existing claim; `StorageBound` reports the difference. |
| `persistentVolumeClaimRetentionPolicy` | The claims' owner references are updated. The pod is not restarted. |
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
- Claims and their data are kept, and `persistentVolumeClaimRetentionPolicy` still applies to them. A claim that does not exist yet is created when the Singleton is started again.
- Changes to `spec.template` are taken up when the Singleton is started again.
- If the pod's node is lost, node-loss handling works as usual, but the pod is not recreated.

Starting again creates the pod as usual. It does not count as a restart (`restartCount` is unchanged), and any crash-loop back-off was cleared by the suspend, so the pod starts at once.

If you manage Singletons with GitOps (Argo CD, Flux), set `suspend` in the source manifest: a sync that applies the manifest without it starts the pod again.

A Singleton that still uses the removed `spec.storage` cannot be suspended until it is [migrated](#migrating-from-specstorage): the admission policy checks the whole spec on every spec change.

## Moving from a StatefulSet

A StatefulSet's `template` and `persistentVolumeClaimRetentionPolicy` can be pasted in unchanged. Paste its `volumeClaimTemplates` entries under `volumeClaims` (rename the key; the entries themselves are unchanged). Drop `replicas`, `selector`, `serviceName` and `podManagementPolicy`.

To keep the StatefulSet's data, take over its claim:

1. Delete the StatefulSet with `--cascade=orphan`, then delete its pod, so nothing uses the claim any more.

   > **Warning:** without `--cascade=orphan`, a StatefulSet with `persistentVolumeClaimRetentionPolicy.whenDeleted: Delete` deletes its claims, and your data, with it.

2. Check that nothing owns the claim any more. This must print nothing:

   ```powershell
   kubectl get pvc data-web-0 -o jsonpath='{.metadata.ownerReferences}'
   ```

   The operator refuses a claim that something other than a Singleton owns (`ClaimOwnedElsewhere`), because deleting that owner would delete the claim. It does not remove the owner reference for you.

3. Set `claimName` on the `volumeClaims` entry to the existing claim, for example `data-web-0`.
4. Label the claim so the operator may take it over:

   ```powershell
   kubectl label pvc data-web-0 odickins.github.io/singleton=my-service
   ```

5. Apply the Singleton.

Until the claim is labelled, the Singleton reports `ClaimNameConflict` and does not start the pod. While another pod still uses the claim (for example the StatefulSet's pod, still terminating), it reports `ClaimInUse` and starts its pod once that pod is gone.

A claim labelled for another Singleton cannot be relabelled for this one in one step: the admission policy denies it. Remove the label once the other Singleton no longer uses the claim, then add the new one; this Singleton still waits until no other pod uses the claim.

## Migrating from `spec.storage`

Earlier versions declared storage with `spec.storage`. That field has been removed. A Singleton that still uses it keeps working: the operator reads it as the equivalent `volumeClaims`, `volumeMounts` and retention policy, and publishes a `StorageFieldRemoved` warning event (once per change of the Singleton, per operator start). Its pod is recreated once when you upgrade the operator, because the translated template differs from what the old version built.

Each `spec.storage` entry maps to the new fields like this:

| `spec.storage[]` | Replacement |
|---|---|
| `name` | `volumeClaims[].metadata.name`. Keep the same name: the claim is still `<singleton>-<name>`, so the pod keeps its data. |
| `size` | `volumeClaims[].spec.resources.requests.storage` |
| `storageClassName` | `volumeClaims[].spec.storageClassName`, unchanged |
| `mountPath` | A `volumeMounts` entry (`name: <name>`, `mountPath: <mountPath>`) in every container that needs the volume. The old version mounted it into every container and init container. |
| `retainOnDelete` | `persistentVolumeClaimRetentionPolicy.whenDeleted`, which now applies to all claims of the Singleton. Use `Delete` only if every entry said `retainOnDelete: false`; otherwise `Retain` (what the operator assumes until you migrate). |

For example:

```yaml
# Before
spec:
  storage:
    - name: data
      size: 2Gi
      mountPath: /app/data
      retainOnDelete: true
  template:
    spec:
      containers:
        - name: app
          image: louislam/uptime-kuma:1

# After
spec:
  volumeClaims:
    - metadata:
        name: data
      spec:
        resources:
          requests:
            storage: 2Gi
  persistentVolumeClaimRetentionPolicy:
    whenDeleted: Retain
  template:
    spec:
      containers:
        - name: app
          image: louislam/uptime-kuma:1
          volumeMounts:
            - name: data
              mountPath: /app/data
```

Make the whole change in one update: remove `spec.storage` and add its replacements together. The admission policy rejects any other change to the spec of a Singleton that still sets `spec.storage`. Migrating can recreate the pod once more, for example when you mount the volume only into the containers that need it.

## Next

- [Status and metrics](../README.md#status-and-metrics): how to see what the Singleton is doing.
- [The at-most-one guarantee](../README.md#the-at-most-one-guarantee): what the operator promises, and how.
