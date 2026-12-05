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

- `whenDeleted: Retain` (default): the claims, and your data, are kept. Delete them by hand when you no longer need them.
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

## Moving from a StatefulSet

A StatefulSet's `template` and `persistentVolumeClaimRetentionPolicy` can be pasted in unchanged. Paste its `volumeClaimTemplates` entries under `volumeClaims` (rename the key; the entries themselves are unchanged). Drop `replicas`, `selector`, `serviceName` and `podManagementPolicy`.

To keep the StatefulSet's data, take over its claim:

1. Delete the StatefulSet with `--cascade=orphan`, then delete its pod, so nothing uses the claim any more.
2. Set `claimName` on the `volumeClaims` entry to the existing claim, for example `data-web-0`.
3. Label the claim so the operator may take it over:

   ```powershell
   kubectl label pvc data-web-0 odickins.github.io/singleton=my-service
   ```

4. Apply the Singleton.

Until the claim is labelled, the Singleton reports `ClaimNameConflict` and does not start the pod. A claim already labelled for another Singleton is never taken.

## Next

- [Status and metrics](../README.md#status-and-metrics): how to see what the Singleton is doing.
- [The at-most-one guarantee](../README.md#the-at-most-one-guarantee): what the operator promises, and how.
