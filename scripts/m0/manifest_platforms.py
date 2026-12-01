"""Print the OS/architecture pairs a manifest index declares, one per line.

Buildx adds attestation manifests to a multi-platform index. They carry build provenance,
not a runnable image, and have `unknown` for both os and architecture, so they are skipped:
counting them would let the check pass on an index with one real image.
"""

import json
import sys


def main(argv: list[str]) -> int:
    if len(argv) != 1:
        print("usage: manifest-platforms.py <manifest.json>", file=sys.stderr)
        return 2

    with open(argv[0], encoding="utf-8") as handle:
        manifest = json.load(handle)

    platforms = set()
    for entry in manifest.get("manifests", []):
        platform = entry.get("platform") or {}
        architecture = platform.get("architecture")
        operating_system = platform.get("os")
        if not architecture or not operating_system:
            continue
        if architecture == "unknown" or operating_system == "unknown":
            continue
        platforms.add(f"{operating_system}/{architecture}")

    for platform in sorted(platforms):
        print(platform)

    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
