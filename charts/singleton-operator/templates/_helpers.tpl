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

{{/* Username the API server sees for the operator; used by the pod admission policy. */}}
{{- define "singleton-operator.serviceAccountUser" -}}
system:serviceaccount:{{ .Release.Namespace }}:{{ include "singleton-operator.serviceAccountName" . }}
{{- end }}

{{- define "singleton-operator.image" -}}
{{- $repository := required "image.repository is required, e.g. --set image.repository=ghcr.io/<owner>/singleton-operator" .Values.image.repository }}
{{- if .Values.image.digest }}
{{- printf "%s@%s" $repository .Values.image.digest }}
{{- else }}
{{- printf "%s:%s" $repository (default .Chart.AppVersion .Values.image.tag) }}
{{- end }}
{{- end }}
