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
{{- include "forgefleet-gateway.validateLabels" . -}}
{{ toYaml . }}
{{- end }}
{{- end -}}

{{/*
Every label map is a map of string values. `toYaml` preserves the value's type, so a numeric or
boolean label value would render an unquoted YAML scalar that Kubernetes cannot decode into
`map[string]string`. A numeric namespace is refused for the same reason; a label value is refused
rather than coerced so a `--set-json` typo does not silently become a different label.
*/}}
{{- define "forgefleet-gateway.validateLabels" -}}
{{- $labels := . -}}
{{- if $labels -}}
{{- if not (kindIs "map" $labels) -}}
{{- fail (printf "labels must be a map of string values (got %s)" (kindOf $labels)) -}}
{{- end -}}
{{- range $key, $value := $labels -}}
{{- if not (kindIs "string" $value) -}}
{{- fail (printf "label %q must have a string value (got %v); use --set-string, or quote the value in --set-json" $key $value) -}}
{{- end -}}
{{- end -}}
{{- end -}}
{{- end -}}

{{/*
True when the argument is a DNS-1123 label, the shape a namespace name must have. The value is
passed through raw so a number or a boolean is refused: `--set namespace=123` would otherwise render
a YAML integer, and the API server rejects that even though the string "123" is a valid label.
*/}}
{{- define "forgefleet-gateway.validNamespace" -}}
{{- $value := . -}}
{{- if and (kindIs "string" $value) (gt (len $value) 0) (le (len $value) 63) (regexMatch `^[a-z0-9]([-a-z0-9]*[a-z0-9])?$` $value) -}}true{{- end -}}
{{- end -}}

{{/*
True when the argument is an integer in 1..65535. `int` coerces `true` to 1 and truncates 443.5 to
443, so the type is checked through its string form before conversion; a typo becomes a render
failure rather than an in-range port nobody chose.
*/}}
{{- define "forgefleet-gateway.validPort" -}}
{{- $value := toString . -}}
{{- if and (regexMatch `^[0-9]+$` $value) (ge (int $value) 1) (le (int $value) 65535) -}}true{{- end -}}
{{- end -}}

{{/*
True when the argument is an IPv4 or IPv6 CIDR. The template has no IP-address parser, so this is a
syntax check, not a routing test: it rejects the malformed value before the API server sees it. The
IPv6 branches cover full, compressed, and IPv4-embedded forms; a malformed value returns empty, so
a caller compares the result with "true" rather than treating a non-empty string as success.
*/}}
{{- define "forgefleet-gateway.validCidr" -}}
{{- $value := . -}}
{{- $hex := `[0-9a-fA-F]{1,4}` -}}
{{- $octet := `(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])` -}}
{{- $v4 := printf `%s(?:\.%s){3}` $octet $octet -}}
{{- $ipv4 := printf `^%s/(?:3[0-2]|[12]?[0-9])$` $v4 -}}
{{- $ipv6Parts := list
  (printf `(?:%s:){7}%s` $hex $hex)
  (printf `(?:%s:){1,7}:` $hex)
  (printf `(?:%s:){1,6}:%s` $hex $hex)
  (printf `(?:%s:){1,5}(?::%s){1,2}` $hex $hex)
  (printf `(?:%s:){1,4}(?::%s){1,3}` $hex $hex)
  (printf `(?:%s:){1,3}(?::%s){1,4}` $hex $hex)
  (printf `(?:%s:){1,2}(?::%s){1,5}` $hex $hex)
  (printf `%s:(?::%s){1,6}` $hex $hex)
  (printf `(?::(?::%s){1,7}|::)` $hex)
  (printf `(?:%s:){6}%s` $hex $v4)
  (printf `::(?:%s:){0,5}%s` $hex $v4)
  (printf `%s::(?:%s:){0,4}%s` $hex $hex $v4)
  (printf `%s:%s::(?:%s:){0,3}%s` $hex $hex $hex $v4)
  (printf `(?:%s:){2}%s::(?:%s:){0,2}%s` $hex $hex $hex $v4)
  (printf `(?:%s:){3}%s::(?:%s:){0,1}%s` $hex $hex $hex $v4)
  (printf `(?:%s:){4}%s::%s` $hex $hex $v4)
-}}
{{- $ipv6 := printf `^(?:%s)/(?:12[0-8]|1[01][0-9]|[1-9]?[0-9])$` (join "|" $ipv6Parts) -}}
{{- if or (regexMatch $ipv4 $value) (regexMatch $ipv6 $value) -}}true{{- end -}}
{{- end -}}
