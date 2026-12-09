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

{{/*
True when the argument is an IPv4 or IPv6 CIDR. The template has no IP-address parser, so this is a
syntax check, not a routing test: it rejects the malformed value before the API server sees it. The
IPv6 branch covers the full, compressed, and IPv4-mapped forms; a malformed value returns empty, so
a caller compares the result with "true" rather than treating a non-empty string as success.
*/}}
{{- define "forgefleet-gateway.validCidr" -}}
{{- $value := . -}}
{{- $octet := `(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])` -}}
{{- $ipv4 := printf `^%s(?:\.%s){3}/(?:3[0-2]|[12]?[0-9])$` $octet $octet -}}
{{- $ipv6 := `^(([0-9a-fA-F]{1,4}:){7}[0-9a-fA-F]{1,4}|([0-9a-fA-F]{1,4}:){1,7}:|([0-9a-fA-F]{1,4}:){1,6}:[0-9a-fA-F]{1,4}|([0-9a-fA-F]{1,4}:){1,5}(:[0-9a-fA-F]{1,4}){1,2}|([0-9a-fA-F]{1,4}:){1,4}(:[0-9a-fA-F]{1,4}){1,3}|([0-9a-fA-F]{1,4}:){1,3}(:[0-9a-fA-F]{1,4}){1,4}|([0-9a-fA-F]{1,4}:){1,2}(:[0-9a-fA-F]{1,4}){1,5}|[0-9a-fA-F]{1,4}:((:[0-9a-fA-F]{1,4}){1,6})|:((:[0-9a-fA-F]{1,4}){1,7}|:)|::(ffff(:0{1,4})?:)?((25[0-5]|(2[0-4]|1?[0-9])?[0-9])\.){3}(25[0-5]|(2[0-4]|1?[0-9])?[0-9])|([0-9a-fA-F]{1,4}:){1,4}:((25[0-5]|(2[0-4]|1?[0-9])?[0-9])\.){3}(25[0-5]|(2[0-4]|1?[0-9])?[0-9]))/(12[0-8]|1[01][0-9]|[1-9]?[0-9])$` -}}
{{- if or (regexMatch $ipv4 $value) (regexMatch $ipv6 $value) -}}true{{- end -}}
{{- end -}}
