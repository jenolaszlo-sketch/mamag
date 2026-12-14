from collections import defaultdict
import json
from pathlib import Path
import re
import sys

legacy = re.compile(r"^Penghou\.(?:Zhinu|Fuwen)(?:\.|/)", re.I)
downstream = re.compile(r"^Pilandok(?:\.|/)", re.I)
vitally_pinned = {"System.Text.Json": "10.0.16", "Penghou.Workflow.Abstractions": "1.0.0"}
official = "https://api.nuget.org/v3/index.json"
windows_defaults = {r"C:\Program Files (x86)\Microsoft SDKs\NuGetPackages", r"C:\Program Files\dotnet\library-packs"}
root, output = (Path(arg) for arg in sys.argv[1:])
all_cells = {}
observed_sources = defaultdict(set)
for path in sorted(root.glob("mamag-qualification-*/source-assets/*.json")):
    platform = path.parents[1].name.removeprefix("mamag-qualification-")
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    config = data["project"]["restore"]
    audit = config.get("restoreAuditProperties", {})
    sources = {source.rstrip("\\/") for source in config["sources"]}
    expected_sources = {official} | (windows_defaults if platform == "windows-latest" else set())
    if official not in sources or not sources <= expected_sources or audit != {"enableAudit": "true", "auditLevel": "low", "auditMode": "all"}:
        raise SystemExit(f"Audit settings or sources differ in {platform}/{path.name}.")
    observed_sources[platform].update(sources)
    logs = data.get("logs", [])
    if any(entry["level"].lower() in {"warning", "error"} for entry in logs):
        raise SystemExit(f"Unresolved package diagnostic in {platform}/{path.name}.")
    for tfm, graph in data["targets"].items():
        if tfm not in {"net8.0", "net10.0"}:
            raise SystemExit(f"Unexpected framework {tfm} in {platform}/{path.name}.")
        packages = {}
        for package, resolved in graph.items():
            if resolved["type"] != "package":
                continue
            if legacy.match(package) or downstream.match(package):
                raise SystemExit(f"Unexpected dependency direction: {package} in {platform}/{path.name}/{tfm}.")
            identity, version = package.rsplit("/", 1)
            if identity in vitally_pinned and version != vitally_pinned[identity]:
                raise SystemExit(f"Unexpected pinned dependency: {package} in {platform}/{path.name}/{tfm}.")
            packages[package] = data["libraries"][package]["sha512"]
        all_cells.setdefault(platform, {})[f"{path.stem}/{tfm}"] = packages

by_package = defaultdict(set)
for cells in all_cells.values():
    for packages in cells.values():
        for package, sha in packages.items():
            by_package[package].add(sha)
if any(len(hashes) != 1 for hashes in by_package.values()):
    raise SystemExit("The same package identity resolved divergent hashes.")
for platform, cells in all_cells.items():
    for name in ("Mamag.Runtime.Agents", "Mamag.Runtime.Sample", "Mamag.Runtime.Hosting.Tests"):
        result = cells.get(f"{name}/net8.0", {})
        if "System.Text.Json/10.0.16" not in result:
            raise SystemExit(f"Required servicing pin missing in {platform}/{name}/net8.0.")

counts = {platform: len(cells) for platform, cells in all_cells.items()}
complete = set(all_cells) == {"ubuntu-latest", "windows-latest"} and counts == {"ubuntu-latest": 54, "windows-latest": 54}
different_graphs = []
if complete:
    linux, windows = (all_cells[name] for name in ("ubuntu-latest", "windows-latest"))
    if linux.keys() != windows.keys():
        raise SystemExit("The two platforms did not produce the same project and framework matrix.")
    different_graphs = [cell for cell in sorted(linux) if linux[cell] != windows[cell]]
report = {"recorded_cells": counts, "complete_two_platform_snapshot": complete,
          "sources": {platform: sorted(values) for platform, values in sorted(observed_sources.items())},
          "dependencies_differing_by_platform": different_graphs,
          "resolved_packages": {package: next(iter(hashes)) for package, hashes in sorted(by_package.items())},
          "cells": all_cells}
output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
print(f"Recorded restore cells: {counts}. Exact public package identities: {len(by_package)}.")
