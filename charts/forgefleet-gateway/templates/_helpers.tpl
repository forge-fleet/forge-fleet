{{/*
Labels shared by every object in this chart. The selector labels are a separate, immutable subset, so
a future Deployment can use them without carrying a chart version.
*/}}
{{- define "forgefleet-gateway.name" -}}
{{- .Chart.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "forgefleet-gateway.fullname" -}}
{{- if contains .Chart.Name .Release.Name -}}
{{- .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- else -}}
{{- printf "%s-%s" .Release.Name .Chart.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{- end -}}

{{- define "forgefleet-gateway.selectorLabels" -}}
app.kubernetes.io/name: {{ include "forgefleet-gateway.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/component: llm-gateway
{{- end -}}

{{- define "forgefleet-gateway.labels" -}}
{{ include "forgefleet-gateway.selectorLabels" . }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
{{- with .Values.commonLabels }}
{{ toYaml . }}
{{- end }}
{{- end -}}
