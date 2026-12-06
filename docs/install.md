# Installing with Helm

← Back to [Getting started](../README.md#getting-started)

You need:

- Kubernetes **1.30** or later (the admission policies use `ValidatingAdmissionPolicy`).
- Helm 3.8 or later (for OCI charts).

Install the chart from GHCR:

```powershell
helm install singleton-operator oci://ghcr.io/odickins/charts/singleton-operator --namespace singleton-system --create-namespace
```

Add `--version <version>` to pin a release. The published chart already points at the matching image, `ghcr.io/odickins/singleton-operator`. Images are signed with cosign (keyless) and come with an SBOM and provenance.

Check that it is running:

```powershell
kubectl -n singleton-system get deploy,pods
```

## What the chart installs

- The `Singleton` CRD (`singletons.odickins.github.io`, short name `sgl`). It is annotated `helm.sh/resource-policy: keep`, so `helm uninstall` leaves the CRD and every Singleton in place.
- The operator Deployment: two replicas with leader election, spread across nodes, with a PodDisruptionBudget.
- RBAC for the operator, plus aggregation into the built-in `admin`, `edit` and `view` roles, so anyone who can edit a namespace can create Singletons in it.
- The admission policies described in [the at-most-one guarantee](../README.md#the-at-most-one-guarantee).
- A metrics Service on port 8080 (`/metrics`, `/healthz`, `/readyz`).

## Common values

| Value | Default | Purpose |
|---|---|---|
| `image.repository` / `image.tag` / `image.digest` | the published image | Use your own build or registry. A digest takes precedence over the tag. |
| `replicaCount` | `2` | Operator replicas. One leads; the rest stand by. |
| `podAntiAffinity` | `soft` | `hard` requires one node per replica. |
| `crds.install` | `true` | Set `false` to manage the CRD yourself. |
| `rbac.create` | `true` | Set `false` to grant the operator's permissions yourself. |
| `rbac.aggregateToUserRoles` | `true` | Add Singleton permissions to `admin`/`edit`/`view`. |
| `admissionPolicy.enabled` | `true` | The admission policies. Turning them off weakens the at-most-one guarantee. |
| `metrics.serviceMonitor.enabled` | `false` | Create a Prometheus Operator `ServiceMonitor`. |
| `logLevel` | `Information` | `Trace`, `Debug`, `Information`, `Warning` or `Error`. |

See [`values.yaml`](../charts/singleton-operator/values.yaml) for the full list.

### Upgrading

Upgrade the CRD with the operator (the default, `crds.install: true`, does this). If you manage the CRD yourself, apply the new one before upgrading the operator: an older CRD silently drops fields it does not know, such as `spec.suspend`, so a suspended Singleton's pod would keep running, and the operator would rewrite every Singleton's status on each pass (it also reports fields the old CRD drops, such as `status.nodeName` and `status.podIP`).

Do not roll back to 0.1.0 (or any release before `spec.suspend` was added) while a Singleton has `spec.suspend: true`: those releases do not know the field and start the pod again.

### Node-loss recovery for every Singleton

Node-loss recovery is opt-in per Singleton ([how it works, and what you accept](../README.md#recovering-from-a-lost-node-opt-in)). A cluster administrator can instead turn it on for every Singleton that does not set `spec.nodeLossRecovery.enabled` itself:

```powershell
helm upgrade --install singleton-operator oci://ghcr.io/odickins/charts/singleton-operator --namespace singleton-system --set nodeLossRecovery.enabledByDefault=true --set nodeLossRecovery.timeoutSeconds=60
```

| Value | Default | Purpose |
|---|---|---|
| `nodeLossRecovery.enabledByDefault` | `false` | Default for `spec.nodeLossRecovery.enabled`. |
| `nodeLossRecovery.timeoutSeconds` | `60` | Default for `spec.nodeLossRecovery.timeoutSeconds`: seconds after the evicted pod's deletion deadline before it is force-deleted. |

A Singleton's own `spec.nodeLossRecovery` always wins, so a Singleton that must never risk two copies can set `enabled: false`. With this on, every Singleton without its own setting accepts that two copies may briefly run when a node is cut off but not dead.

## Uninstall

```powershell
helm uninstall singleton-operator --namespace singleton-system
```

Singletons, their pods and their claims stay where they are, but nothing manages them any more. To remove everything, delete the CRD. **This deletes every Singleton in the cluster:**

```powershell
kubectl delete crd singletons.odickins.github.io
```

## Next

[Declare your first Singleton](declaring-a-singleton.md).
