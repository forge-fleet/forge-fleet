{{/*
Labels shared by every object in this chart. Kept in one place because ownership is one
concept (docs/architecture/infrastructure-management.md §6): one chart owns the proxy and
its own allow rules, and nothing else edits them.

The selector labels are a separate, immutable subset: a Deployment's selector cannot be
changed after creation, so it must not carry a version.
*/}}
{{- define "forgefleet-egress.name" -}}
{{- .Chart.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "forgefleet-egress.fullname" -}}
{{- if contains .Chart.Name .Release.Name -}}
{{- .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- else -}}
{{- printf "%s-%s" .Release.Name .Chart.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{- end -}}

{{- define "forgefleet-egress.selectorLabels" -}}
app.kubernetes.io/name: {{ include "forgefleet-egress.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/component: egress-proxy
{{- end -}}

{{- define "forgefleet-egress.labels" -}}
{{ include "forgefleet-egress.selectorLabels" . }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
{{- with .Values.commonLabels }}
{{ toYaml . }}
{{- end }}
{{- end -}}

{{/*
The chart-owned ACL file that guarantees the include directory is never empty. Squid treats
a glob that matches nothing as a fatal configuration error, so mounting an absent or empty
ConfigMap without this placeholder would crash the proxy instead of leaving it denying.
*/}}
{{- define "forgefleet-egress.placeholderAclName" -}}
{{ include "forgefleet-egress.fullname" . }}-acl-base
{{- end -}}
