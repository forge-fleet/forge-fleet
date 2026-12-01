{{/*
Common labels. Kept in one place so every object in the chart carries the same
ownership metadata (infrastructure-management.md §6: one owner of desired state).
*/}}
{{- define "forgefleet.labels" -}}
app.kubernetes.io/name: {{ .Chart.Name }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
{{- with .Values.commonLabels }}
{{ toYaml . }}
{{- end }}
{{- end -}}

{{/*
Pod Security Admission labels for a namespace, from a values entry that is either
`restricted`, `baseline`, or `privileged`. Enforce, audit, and warn are set together
so a downgrade is visible rather than silent (SPEC §17 SEC-02).
*/}}
{{- define "forgefleet.podSecurityLabels" -}}
pod-security.kubernetes.io/enforce: {{ . }}
pod-security.kubernetes.io/enforce-version: latest
pod-security.kubernetes.io/audit: {{ . }}
pod-security.kubernetes.io/audit-version: latest
pod-security.kubernetes.io/warn: {{ . }}
pod-security.kubernetes.io/warn-version: latest
{{- end -}}
