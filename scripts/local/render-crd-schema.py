#!/usr/bin/env python3
"""Render the editor's JSON schema for an EgressProfile from the CRD.

The YAML extension wants a plain JSON Schema; a cluster wants a CRD. Keeping two
hand-written copies drifts, so this derives the editor copy from the CRD and the CRD
stays authoritative. `make crd-schema` checks that the committed copy is current.
"""
import json
import subprocess
import sys

CRD = "deploy/crds/egressprofile.yaml"
OUT = "deploy/crds/egressprofile.schema.json"
VERSION = "v1alpha1"
API = f"forgefleet.io/{VERSION}"


def render() -> dict:
    crd = json.loads(
        subprocess.run(
            ["kubectl", "create", "--dry-run=client", "-f", CRD, "-o", "json"],
            check=True, capture_output=True, text=True,
        ).stdout
    )
    version = next(v for v in crd["spec"]["versions"] if v["name"] == VERSION)
    spec = version["schema"]["openAPIV3Schema"]["properties"]["spec"]

    return {
        "description": (
            "Editor-only JSON Schema for an EgressProfile, derived from "
            f"{CRD}. Not applied to a cluster; regenerate with `make crd-schema`."
        ),
        "type": "object",
        "required": ["apiVersion", "kind", "metadata", "spec"],
        "properties": {
            "apiVersion": {"const": API},
            "kind": {"const": "EgressProfile"},
            "metadata": {
                "type": "object",
                "required": ["name"],
                "properties": {
                    "name": {"type": "string"},
                    "labels": {"type": "object", "additionalProperties": {"type": "string"}},
                    "annotations": {"type": "object", "additionalProperties": {"type": "string"}},
                },
            },
            "spec": spec,
        },
    }


if __name__ == "__main__":
    text = json.dumps(render(), indent=2, sort_keys=True) + "\n"
    if "--check" in sys.argv:
        current = open(OUT, encoding="utf-8").read()
        if current != text:
            sys.exit(f"{OUT} is stale; run `make crd-schema`")
        print(f"{OUT} is current")
    else:
        with open(OUT, "w", encoding="utf-8") as f:
            f.write(text)
        print(f"wrote {OUT}")
