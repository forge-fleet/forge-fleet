#!/usr/bin/env python3
"""Fail when the ruleset inlined in lima.yaml differs from forge-egress.nft.

Lima's provisioner can only take a URL or inline `content` for a file, never a host
path, so the ruleset exists twice: once as the readable source, once inlined for the
first boot. Two copies drift silently, and a drifted copy is a firewall that no
longer matches the documented policy, so they are compared here.
"""
import pathlib
import sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
SOURCE = ROOT / "infrastructure/local/forge-egress.nft"
LIMA = ROOT / "infrastructure/local/lima.yaml"
MARK = "path: /etc/nftables.d/forge-egress.nft"


def extract_inline() -> str:
    lines = LIMA.read_text(encoding="utf-8").splitlines()
    start = next((i for i, l in enumerate(lines) if MARK in l), None)
    if start is None:
        sys.exit(f"{MARK} not found in {LIMA}")
    body = next((i for i in range(start, len(lines)) if lines[i].strip() == "content: |"), None)
    if body is None:
        sys.exit("content: | not found after the ruleset path")

    indent = " " * (len(lines[body]) - len(lines[body].lstrip()) + 2)
    out = []
    for line in lines[body + 1:]:
        if line.strip() and not line.startswith(indent):
            break
        out.append(line[len(indent):] if line.strip() else "")
    while out and not out[-1].strip():
        out.pop()
    return "\n".join(out)


def main() -> None:
    source = SOURCE.read_text(encoding="utf-8").rstrip("\n")
    inline = extract_inline().rstrip("\n")
    if source != inline:
        sys.exit(
            "the ruleset inlined in lima.yaml has drifted from forge-egress.nft.\n"
            "Re-inline it: python3 scripts/local/check-lima-egress.py --fix"
        )
    print("inlined ruleset matches forge-egress.nft")


def fix() -> None:
    source = SOURCE.read_text(encoding="utf-8").rstrip("\n")
    lines = LIMA.read_text(encoding="utf-8").splitlines()
    start = next(i for i, l in enumerate(lines) if MARK in l)
    body = next(i for i in range(start, len(lines)) if lines[i].strip() == "content: |")
    indent = " " * (len(lines[body]) - len(lines[body].lstrip()) + 2)
    end = body + 1
    while end < len(lines) and (not lines[end].strip() or lines[end].startswith(indent)):
        if lines[end].strip() and not lines[end].startswith(indent):
            break
        end += 1
    new = [(indent + l) if l.strip() else "" for l in source.split("\n")]
    lines[body + 1:end] = new
    LIMA.write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("re-inlined forge-egress.nft into lima.yaml")


if __name__ == "__main__":
    fix() if "--fix" in sys.argv else main()
