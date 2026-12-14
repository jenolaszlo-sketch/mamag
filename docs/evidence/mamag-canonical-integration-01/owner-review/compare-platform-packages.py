from hashlib import sha256
import json
from pathlib import Path
import sys
from zipfile import ZipFile


def files(directory):
    return {path.name: path for path in directory.iterdir() if path.suffix in {".nupkg", ".snupkg"}}


def payload(path):
    with ZipFile(path) as archive:
        return {entry: sha256(archive.read(entry)).hexdigest() for entry in archive.namelist()
                if entry not in {"[Content_Types].xml", "_rels/.rels"}
                and not entry.startswith("package/services/metadata/core-properties/")}


ubuntu, windows, receipt = (Path(arg) for arg in sys.argv[1:])
left, right = files(ubuntu), files(windows)
if len(left) != 22 or set(left) != set(right):
    raise SystemExit("The two platforms did not produce the same package and symbol inventory.")
rows = {}
for name in sorted(left):
    old, new = payload(left[name]), payload(right[name])
    rows[name] = {"same_archive": sha256(left[name].read_bytes()).digest() == sha256(right[name].read_bytes()).digest(),
                  "only_ubuntu": sorted(old.keys() - new.keys()), "only_windows": sorted(new.keys() - old.keys()),
                  "changed_payload": sorted(entry for entry in old.keys() & new.keys() if old[entry] != new[entry])}
receipt.write_text(json.dumps(rows, indent=2) + "\n", encoding="utf-8")
same = sum(not (row["only_ubuntu"] or row["only_windows"] or row["changed_payload"]) for row in rows.values())
print(f"Cross-platform logical payloads matched in {same} of {len(rows)} archives.")
