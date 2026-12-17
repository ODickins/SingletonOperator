{{- define "singleton-operator.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "singleton-operator.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{- define "singleton-operator.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
{{- end }}

{{- define "singleton-operator.selectorLabels" -}}
app.kubernetes.io/name: {{ include "singleton-operator.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{- define "singleton-operator.labels" -}}
helm.sh/chart: {{ include "singleton-operator.chart" . }}
{{ include "singleton-operator.selectorLabels" . }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
app.kubernetes.io/part-of: singleton-operator
{{- end }}

{{- define "singleton-operator.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "singleton-operator.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- required "serviceAccount.name is required when serviceAccount.create=false" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{/*
OPERATOR_NAME for the operator container. Program.cs passes it to KubeOps as settings.Name, and
KubeOps names its leader-election Lease "<settings.Name>-leader" (KubernetesLeaderElectorFactory),
in the pod's own namespace. The leader-election Role grants get/update on exactly that Lease name,
so both come from these two helpers and cannot drift apart.
*/}}
{{- define "singleton-operator.operatorName" -}}
{{- include "singleton-operator.fullname" . }}
{{- end }}

{{- define "singleton-operator.leaseName" -}}
{{- include "singleton-operator.operatorName" . }}-leader
{{- end }}

{{/* Username the API server sees for the operator; used by the pod admission policy. */}}
{{- define "singleton-operator.serviceAccountUser" -}}
system:serviceaccount:{{ .Release.Namespace }}:{{ include "singleton-operator.serviceAccountName" . }}
{{- end }}

{{/*
The operator image reference. First match wins:
1. image.digest: <repository>@<digest>, an explicit pin.
2. image.tag: <repository>:<tag>. An explicit tag always means what it says, so a user's own build
   or an older version is never silently replaced by the published pin.
3. The published pin: <repository>@<digest> from the Chart.yaml annotations
   odickins.github.io/image-repository and odickins.github.io/image-digest, which the release
   workflow sets to the signed multi-arch index, so a plain install pulls exactly the image that was
   signed. Read from .Chart, never from values: .Chart is always the chart being rendered, while
   values carry over from an older release (helm upgrade --reuse-values) or are copied from
   helm show values into values files, and a pin there would keep running the older image.
   Only while image.repository is still the annotated repository: the digest names an index in that
   repository and means nothing in another one (a single-platform mirror or a user's own build
   has other digests).
4. <repository>:<appVersion>.
*/}}
{{- define "singleton-operator.image" -}}
{{- $image := .Values.image }}
{{- $repository := required "image.repository is required, e.g. --set image.repository=ghcr.io/<owner>/singleton-operator" $image.repository }}
{{- $annotations := .Chart.Annotations | default dict }}
{{- $publishedRepository := index $annotations "odickins.github.io/image-repository" | default "" }}
{{- $publishedDigest := index $annotations "odickins.github.io/image-digest" | default "" }}
{{- if $image.digest }}
{{- printf "%s@%s" $repository $image.digest }}
{{- else if $image.tag }}
{{- printf "%s:%s" $repository $image.tag }}
{{- else if and $publishedDigest $publishedRepository (eq $repository $publishedRepository) }}
{{- printf "%s@%s" $repository $publishedDigest }}
{{- else }}
{{- printf "%s:%s" $repository .Chart.AppVersion }}
{{- end }}
{{- end }}

{{/*
Name of every cluster-scoped object the chart owns (ClusterRoles, ClusterRoleBinding, admission
policies), with a suffix where there are several. Deliberately the same for every release and
independent of nameOverride/fullnameOverride: the operator supports one install per cluster. Two
installs would each add a pod admission policy that exempts only their own ServiceAccount (so
neither operator could create a Singleton pod) and each lead with their own Lease (two operators
reconciling the same Singletons). With one fixed name, a second install collides with the first,
and Helm refuses it because the objects belong to another release.
*/}}
{{- define "singleton-operator.clusterName" -}}
singleton-operator
{{- end }}

{{/*
The first object in .objects (ClusterRoles, ClusterRoleBindings, admission policies as returned by
lookup) that belongs to another install of this chart, described for an error message, or "" when
there is none. An object belongs to this chart when it carries app.kubernetes.io/part-of:
singleton-operator, and to this release when Helm's ownership annotations name .releaseName in
.releaseNamespace. Objects of this chart without those annotations (e.g. applied from helm
template output) count as another install too. The CRD is never passed in: it is kept on
uninstall (helm.sh/resource-policy: keep) and must not block a reinstall.
*/}}
{{- define "singleton-operator.foreignInstall" -}}
{{- $found := "" }}
{{- range $obj := .objects }}
{{- if not $found }}
{{- $metadata := $obj.metadata | default dict }}
{{- $labels := $metadata.labels | default dict }}
{{- if eq (index $labels "app.kubernetes.io/part-of" | default "") "singleton-operator" }}
{{- $annotations := $metadata.annotations | default dict }}
{{- $release := index $annotations "meta.helm.sh/release-name" | default "" }}
{{- $namespace := index $annotations "meta.helm.sh/release-namespace" | default "" }}
{{- if not (and (eq $release $.releaseName) (eq $namespace $.releaseNamespace)) }}
{{- if $release }}
{{- $found = printf "%s %s belongs to Helm release %s in namespace %s" $obj.kind $metadata.name $release $namespace }}
{{- else }}
{{- $found = printf "%s %s was not installed by Helm" $obj.kind $metadata.name }}
{{- end }}
{{- end }}
{{- end }}
{{- end }}
{{- end }}
{{- $found }}
{{- end }}

{{/*
Install-time guard against a second install in the same cluster: fails the install with a clear
message when another release's cluster-scoped objects exist. Best effort only: lookup returns
nothing under helm template and client-side dry runs, so tools that render with helm template
(e.g. Argo CD) skip it. The fixed cluster-scoped names still make Helm itself refuse a second
install. A second install applied by such a tool takes over the first install's objects instead
of adding a second pod policy: the ClusterRoleBinding and the pod policy's exemption move to its
ServiceAccount, and the first operator is refused (docs/install.md). Runs on install only, never on upgrade: an upgrade keeps the release's own
objects. Skipped when the release renders no
cluster-scoped object: such an installer may not be allowed to list cluster-scoped objects, and
lookup fails on a forbidden list.
*/}}
{{- define "singleton-operator.assertSingleInstall" -}}
{{- $v := .Values }}
{{- if and .Release.IsInstall (or $v.crds.install $v.rbac.create $v.rbac.aggregateToUserRoles $v.admissionPolicy.enabled) }}
{{- $kinds := list (list "rbac.authorization.k8s.io/v1" "ClusterRole") (list "rbac.authorization.k8s.io/v1" "ClusterRoleBinding") }}
{{- if .Capabilities.APIVersions.Has "admissionregistration.k8s.io/v1/ValidatingAdmissionPolicy" }}
{{- $kinds = append $kinds (list "admissionregistration.k8s.io/v1" "ValidatingAdmissionPolicy") }}
{{- end }}
{{- $objects := list }}
{{- range $kind := $kinds }}
{{- $list := lookup (index $kind 0) (index $kind 1) "" "" }}
{{- range $obj := ($list.items | default list) }}
{{- $objects = append $objects (merge (dict "kind" (index $kind 1)) $obj) }}
{{- end }}
{{- end }}
{{- $foreign := include "singleton-operator.foreignInstall" (dict "objects" $objects "releaseName" .Release.Name "releaseNamespace" .Release.Namespace) }}
{{- if $foreign }}
{{- fail (printf "singleton-operator is already installed in this cluster: %s. Only one install per cluster is supported: two installs lock each other out of creating Singleton pods. Upgrade the existing release instead, or uninstall it first (the Singleton CRD and every Singleton are kept). If that release no longer exists (for example its namespace was deleted), install with its release name and namespace, or delete its leftover objects: kubectl delete clusterrole,clusterrolebinding,validatingadmissionpolicy,validatingadmissionpolicybinding -l app.kubernetes.io/part-of=singleton-operator. The Singleton CRD is kept and still names the old release, so to install under another release name or namespace, also hand it to the new release first (kubectl annotate crd singletons.odickins.github.io meta.helm.sh/release-name=<release> meta.helm.sh/release-namespace=<namespace> --overwrite) or install with --set crds.install=false." $foreign) }}
{{- end }}
{{- end }}
{{- end }}
