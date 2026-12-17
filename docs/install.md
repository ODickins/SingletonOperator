# Installing with Helm

← Back to [Getting started](../README.md#getting-started)

You need:

- Kubernetes **1.30** or later (the admission policies use `ValidatingAdmissionPolicy`).
- Helm 3.8 or later (for OCI charts).

Install the chart from GHCR:

```powershell
helm install singleton-operator oci://ghcr.io/odickins/charts/singleton-operator --version 0.1.0 --namespace singleton-system --create-namespace
```

Without `--version`, Helm installs the latest release. The published chart already points at the matching image, `ghcr.io/odickins/singleton-operator`, by digest. See [the operator image](#the-operator-image).

Install the chart **once per cluster**. See [one install per cluster](#one-install-per-cluster).

Check that it is running:

```powershell
kubectl -n singleton-system get deploy,pods
```

## The operator image

The image is built for `linux/amd64` and `linux/arm64` (one multi-arch index), so the operator runs on amd64, arm64 and mixed clusters. Each release image is signed with cosign (keyless, by the release workflow) and comes with an SBOM and provenance attestation for each platform.

The published chart pins the image to the digest of that signed index, so a default install pulls exactly the image that was signed, even if the tag is later pushed again. The release workflow writes this pin into the chart's own `Chart.yaml`, as the annotations `odickins.github.io/image-repository` and `odickins.github.io/image-digest` (`helm show chart` prints them). It is not a value, so you cannot set it, and it always belongs to the chart version you install. Values carried over from an older release (`helm upgrade --reuse-values`) or copied into a values file (`helm show values`) therefore cannot keep an older image running under a newer chart. The chart picks the image reference in this order:

1. `image.digest`, if you set it: `<repository>@<digest>`.
2. `image.tag`, if you set it: `<repository>:<tag>`.
3. The chart's pinned digest, but only while `image.repository` is still the pinned repository: `<repository>@<pinned digest>`.
4. Otherwise the chart's appVersion as the tag: `<repository>:<appVersion>`.

So an explicit tag or your own repository is never replaced by the published pin. The reverse also holds: an `image.digest` or `image.tag` you set yourself is kept on every upgrade, including with `--reuse-values`, so remove it from your values when you want the new chart's image. To run another version or your own build, set the repository and the tag:

```powershell
helm upgrade --install singleton-operator oci://ghcr.io/odickins/charts/singleton-operator --namespace singleton-system `
  --set image.repository=registry.example.com/singleton-operator --set image.tag=dev
```

A mirror that copies the whole index (for example `crane copy` or `skopeo copy --all`) keeps the digest, but the pinned digest is used only for the pinned repository. To keep the digest pin with a mirror, set it yourself with `--set image.digest=sha256:...`. Without that, the mirror is pulled by the appVersion tag.

To check a signature yourself:

```powershell
cosign verify ghcr.io/odickins/singleton-operator:0.1.0 `
  --certificate-identity-regexp '^https://github.com/ODickins/SingletonOperator/\.github/workflows/release\.yml@refs/tags/v' `
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
```

## What the chart installs

- The `Singleton` CRD (`singletons.odickins.github.io`, short name `sgl`). It is annotated `helm.sh/resource-policy: keep`, so `helm uninstall` leaves the CRD and every Singleton in place.
- The operator Deployment: two replicas with leader election, spread across nodes, with a PodDisruptionBudget.
- RBAC for the operator, plus aggregation into the built-in `admin`, `edit` and `view` roles, so anyone who can edit a namespace can create Singletons in it.
- The admission policies described in [the at-most-one guarantee](../README.md#the-at-most-one-guarantee).
- A metrics Service on port 8080 (`/metrics`, `/healthz`, `/readyz`).
- Optionally, a NetworkPolicy for the operator pods (`networkPolicy.enabled`, off by default; see [network policy and metrics](#network-policy-and-metrics)).

## One install per cluster

The operator manages every Singleton in every namespace, so a cluster has exactly one install of the chart. Do not install it a second time under another release name or in another namespace, not even with `crds.install=false`. Two installs would lock each other out: each adds a pod admission policy that lets only its own operator create Singleton pods, so neither could start or replace a pod. Both operators would also lead at once, each with its own leader Lease, and reconcile the same Singletons.

The chart refuses a second install:

- Its cluster-scoped objects (the operator's `ClusterRole` and `ClusterRoleBinding`, the user-facing `singleton-operator-edit`/`singleton-operator-view` roles and the admission policies) have the same fixed names, starting `singleton-operator`, in every release, whatever `nameOverride` or `fullnameOverride` say. Helm will not take over an object that belongs to another release, so a second `helm install` fails with an `invalid ownership metadata` error that names the existing release.
- Before that, `helm install` looks for these objects from any other release and fails with `singleton-operator is already installed in this cluster: ...`, naming the object and the release that owns it.

`helm upgrade` of the existing release is not affected: the install check runs on install only. To move the operator to another namespace or release name, uninstall it first and then install it again. The CRD and every Singleton are kept. The kept CRD still names the old release, and Helm will not adopt it into a release with another name or namespace. Hand it to the new release before installing, so the new release goes on upgrading it (replace `<release>` and `<namespace>`):

```powershell
kubectl annotate crd singletons.odickins.github.io meta.helm.sh/release-name=<release> meta.helm.sh/release-namespace=<namespace> --overwrite
```

Or install with `--set crds.install=false` and manage the CRD yourself, or reuse the old release name and namespace.

If the owning release no longer exists, for example because its namespace was deleted instead of running `helm uninstall`, its cluster-scoped objects are left behind and `helm uninstall` reports `release: not found`. Install again with the same release name and namespace, which Helm accepts as the owner, or delete the leftovers (the CRD is not included, so Singletons are kept; to install under another name or namespace afterwards, hand the CRD over as above):

```powershell
kubectl delete clusterrole,clusterrolebinding,validatingadmissionpolicy,validatingadmissionpolicybinding -l app.kubernetes.io/part-of=singleton-operator
```

Both checks are best effort:

- The install check uses Helm's `lookup`, which sees nothing under `helm template` or a client-side dry run. Tools that render with `helm template` (such as Argo CD) skip it, and so does Helm's ownership check, because the objects are applied without Helm. A second Argo CD Application, or a second `helm template | kubectl apply`, is therefore not refused: it takes over the fixed-name objects. The ClusterRoleBinding and the pod policy's exemption then name the second install's ServiceAccount, so the first operator's cluster-wide calls are refused (`403`) and it can no longer create Singleton pods. It keeps its leader Lease (the leader-election Role is per release) and reconciles nothing, but its pod stays running and ready: its liveness check treats a refused call as "cannot tell", so nothing restarts it. Two Applications with self-heal keep moving the objects back and forth. Deploy the chart from one Application only.
- The install check needs `list` on `clusterroles`, `clusterrolebindings` and `validatingadmissionpolicies`. Without it, `helm install` fails with the API server's `forbidden` error.
- A release that turns off every cluster-scoped object (`crds.install`, `rbac.create`, `rbac.aggregateToUserRoles` and `admissionPolicy.enabled` all `false`) has nothing to collide on and is not checked.

## Common values

| Value | Default | Purpose |
|---|---|---|
| `image.repository` / `image.tag` / `image.digest` | the published image, by digest | Use your own build or registry. A digest takes precedence over the tag. See [the operator image](#the-operator-image). |
| `replicaCount` | `2` | Operator replicas. One leads; the rest stand by. |
| `podAntiAffinity` | `soft` | `hard` requires one node per replica. |
| `crds.install` | `true` | Set `false` to manage the CRD yourself. |
| `rbac.create` | `true` | Set `false` to grant the operator's permissions yourself. |
| `rbac.aggregateToUserRoles` | `true` | Add Singleton permissions to `admin`/`edit`/`view`. |
| `admissionPolicy.enabled` | `true` | The admission policies. Turning them off weakens the at-most-one guarantee. |
| `metrics.serviceMonitor.enabled` | `false` | Create a Prometheus Operator `ServiceMonitor`. |
| `networkPolicy.enabled` | `false` | Restrict the operator pods' traffic. See [network policy and metrics](#network-policy-and-metrics). |
| `logLevel` | `Information` | `Trace`, `Debug`, `Information`, `Warning` or `Error`. |

See [`values.yaml`](../charts/singleton-operator/values.yaml) for the full list.

### Upgrading

Upgrade with `helm upgrade` and the new chart version. It upgrades the CRD with the operator (the default, `crds.install: true`). If you manage the CRD yourself, apply the new one before upgrading the operator: a CRD older than the operator silently drops fields it does not know, so settings added in the new release would be lost without an error, and the operator would rewrite every Singleton's status on each pass to report fields the old CRD drops. Upgrading the operator alone does not restart Singleton pods (see [detecting spec changes](architecture.md#detecting-spec-changes)).

### Node-loss recovery for every Singleton

Node-loss recovery is opt-in per Singleton ([how it works, and what you accept](../README.md#recovering-from-a-lost-node-opt-in)). A cluster administrator can instead turn it on for every Singleton that does not set `spec.nodeLossRecovery.enabled` itself:

```powershell
helm upgrade --install singleton-operator oci://ghcr.io/odickins/charts/singleton-operator --namespace singleton-system --set nodeLossRecovery.enabledByDefault=true --set nodeLossRecovery.timeoutSeconds=60
```

| Value | Default | Purpose |
|---|---|---|
| `nodeLossRecovery.enabledByDefault` | `false` | Default for `spec.nodeLossRecovery.enabled`. |
| `nodeLossRecovery.timeoutSeconds` | `60` | Default for `spec.nodeLossRecovery.timeoutSeconds`: seconds added to the pod's deletion deadline (and to the loss, its eviction, or its toleration if it was not evicted; see the README) before it is force-deleted. |

A Singleton's own `spec.nodeLossRecovery` always wins, so a Singleton that must never risk two copies can set `enabled: false`. With this on, every Singleton without its own setting accepts that two copies may briefly run when a node is cut off but not dead.

### Operator permissions

The chart grants the operator only what it uses (`rbac.create: true`):

- A ClusterRole, generated from the controller's RBAC attributes ([`files/clusterrole-rules.yaml`](../charts/singleton-operator/files/clusterrole-rules.yaml)): Singletons (read, status, finalizers), pods (read, `create`, `delete`), claims (read, `create`, `patch`; never deleted), nodes (`get`), and core/v1 `events` (`get`, `create`, `update`: KubeOps reads an event by name and either creates it or replaces it with its count raised; it never lists, watches or patches events).
- A Role in the release namespace for leader election: `create` on `leases`, and `get` and `update` on the one Lease the operator uses, `<fullname>-leader` (the operator's `OPERATOR_NAME` plus `-leader`; `kubectl get lease -n <namespace>` shows it). `create` cannot be limited to a name (Kubernetes does not know the name of an object being created when it authorizes the request), so the operator can create other Leases in its namespace but cannot read, renew or take over any Lease but its own.

With `rbac.create=false`, grant the same yourself. If the Lease rule names a different Lease than the operator uses, no replica can ever become leader and no Singleton is reconciled. Each replica then logs a `Leader election: get Lease <namespace>/<name> failed: HTTP 403: ...` warning (at most once a minute) and counts the refusals in `singleton_leader_election_errors_total`.

### Network policy and metrics

The chart can add a NetworkPolicy for the operator pods (`networkPolicy.enabled=true`, CIS 5.3.2). It denies all traffic to and from them except:

- **Ingress** to the probe and metrics port (8080), only from the peers in `networkPolicy.metrics.from`. Empty, the default, lets no pod connect. Add your Prometheus there if it scrapes `/metrics`:

  ```yaml
  networkPolicy:
    enabled: true
    metrics:
      from:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: monitoring
          podSelector:
            matchLabels:
              app.kubernetes.io/name: prometheus
  ```

  Kubelet liveness and readiness probes come from the pod's own node, and most CNIs (Calico and Cilium among them, by default) always allow those, whatever the policy says. If yours does not and the operator pods start failing their probes, add the node CIDRs to `networkPolicy.metrics.from` as an `ipBlock`.
- **Egress** to the API server, on TCP `networkPolicy.apiServer.ports` (default `443` and `6443`) to `networkPolicy.apiServer.cidrs` (default: any address), and to DNS on UDP/TCP 53 (`networkPolicy.dns.to`, default the `kube-dns` pods in `kube-system`; set it to `[]` for any address, for example with a node-local DNS cache).

The API server is not a pod, so a NetworkPolicy can only match it by address and port, and what the policy sees depends on the CNI. Most CNIs apply the policy after kube-proxy has translated the `kubernetes` Service's ClusterIP to an API server endpoint, so the address is a control-plane IP and the port is the endpoint's port: 6443 on kubeadm and kind, 443 on many managed clusters. To narrow egress, list those addresses in `networkPolicy.apiServer.cidrs` and the port in `networkPolicy.apiServer.ports`:

```powershell
kubectl get endpointslices -n default -l kubernetes.io/service-name=kubernetes -o wide
```

Some CNIs do not match the API server with an `ipBlock` at all: Cilium, for example, treats control-plane nodes as cluster entities, not as CIDRs, unless `policy-cidr-match-mode` includes `nodes`. Use your CNI's own policy (such as a CiliumNetworkPolicy with `toEntities: [kube-apiserver]`) there. That is why the policy is off by default: if it blocks the API server the operator can no longer start or replace any Singleton pod.

A current Lease right after enabling the policy proves nothing. CNIs apply a NetworkPolicy to new connections only, and the operator keeps its connection to the API server open, so a policy that blocks the API server may only show days later, when that connection is reset. Check with a fresh connection from a pod that carries the labels in the policy's `podSelector` instead. They are `app.kubernetes.io/name` (the chart name, or `nameOverride`) and `app.kubernetes.io/instance` (the release name); `kubectl get networkpolicy -n singleton-system -o yaml` shows them. Replace `singleton-system` and the label values with yours. The pod connects to the API server by address, as the operator does, so it does not depend on DNS. Its securityContext passes the `restricted` Pod Security Standard. The `sleep` gives the CNI time to apply the policy to the new pod. The command is for PowerShell 7.3 or later. In bash, end the lines with `\` instead of a backtick. In both shells the single quotes leave `$KUBERNETES_SERVICE_HOST` for the pod's shell to expand.

```powershell
kubectl run netcheck -n singleton-system --rm -it --restart=Never --image=curlimages/curl `
  --labels='app.kubernetes.io/name=singleton-operator,app.kubernetes.io/instance=singleton-operator' `
  --override-type=strategic --overrides='{"spec":{"securityContext":{"runAsNonRoot":true,"runAsUser":100,"seccompProfile":{"type":"RuntimeDefault"}},"containers":[{"name":"netcheck","securityContext":{"allowPrivilegeEscalation":false,"capabilities":{"drop":["ALL"]}}}]}}' `
  --command -- sh -c 'sleep 15; curl -sk -o /dev/null -w "%{http_code}\n" --max-time 10 "https://$KUBERNETES_SERVICE_HOST:$KUBERNETES_SERVICE_PORT/version"'
```

The metrics Service and the PodDisruptionBudget select the same labels, so no narrower set exists. The pod has no `http-metrics` port, so it never becomes an endpoint of the Service. While it runs, though, the budget counts it as a healthy pod, so a node drain in those few seconds could evict both operator pods at once: don't drain nodes during the check.

Any HTTP status (`200`, `401` or `403`) means the API server is reachable; `000` means the policy blocks it. Once blocked, the operator logs `Leader election: ... failed` warnings that say `no answer within 10s` or name the connection error.

`/metrics` is served without authentication, like `/healthz` and `/readyz` on the same port. The metrics hold only counts (Singletons per phase, restarts, reconciles by action and outcome, KubeOps queue and watch counters by entity kind) and .NET runtime and HTTP client statistics (which may name the API server address), never a Singleton's name or namespace, so the chart does not add an authenticating proxy (kube-rbac-proxy would add a second image and a TokenReview/SubjectAccessReview round trip per scrape). Anyone who can reach the port can read the counts. If that matters in your cluster, turn on the NetworkPolicy and list only your Prometheus in `networkPolicy.metrics.from`.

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
