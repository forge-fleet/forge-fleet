{{/*
Common labels. One chart, one owner of desired state (infrastructure-management.md §6).
*/}}
{{- define "forgefleet-control-plane.labels" -}}
app.kubernetes.io/name: {{ .Chart.Name }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
{{- with .Values.commonLabels }}
{{ toYaml . }}
{{- end }}
{{- end -}}

{{/*
The image reference. A digest wins because it is immutable; a tag alone is a deliberate
non-reproducible choice and is visible as such here rather than hidden in a template.
*/}}
{{- define "forgefleet-control-plane.image" -}}
{{- if .Values.image.digest -}}
{{ .Values.image.repository }}@{{ .Values.image.digest }}
{{- else if .Values.image.tag -}}
{{ .Values.image.repository }}:{{ .Values.image.tag }}
{{- else -}}
{{ fail "image.digest or image.tag is required" }}
{{- end -}}
{{- end -}}
