"""Compare a second pack, keeping archive and logical payload digests distinct."""

import argparse
import hashlib
import json
from pathlib import Path
from zipfile import ZipFile


def archive_evidence(path):
    with ZipFile(path) as archive:
        names = archive.namelist()
        if len(set(names)) != len(names):
            raise ValueError(f"duplicate entries in {path.name}")
        envelope = {"_rels/.rels", "[Content_Types].xml"}
        envelope.update(name for name in names if name.startswith("package/services/metadata/core-properties/"))
        payload = {name: hashlib.sha256(archive.read(name)).hexdigest() for name in sorted(set(names) - envelope)}
        if not payload or not any(name.endswith(".nuspec") for name in payload):
            raise ValueError(f"missing logical package metadata in {path.name}")
    return {"archive_sha256": hashlib.sha256(path.read_bytes()).hexdigest(), "payload": payload}


parser = argparse.ArgumentParser()
parser.add_argument("first", type=Path)
parser.add_argument("second", type=Path)
parser.add_argument("receipt", type=Path)
parser.add_argument("--require-archive-equality", action="store_true")
args = parser.parse_args()
first = {path.name: path for path in args.first.iterdir() if path.suffix in {".nupkg", ".snupkg"}}
second = {path.name: path for path in args.second.iterdir() if path.suffix in {".nupkg", ".snupkg"}}
if len(first) != 22 or set(first) != set(second):
    raise SystemExit("The two packs did not produce the same 11 package and symbol pairs.")
rows = {}
for name in sorted(first):
    primary = archive_evidence(first[name])
    repeat = archive_evidence(second[name])
    rows[name] = {"first": primary, "second": repeat, "payload_equal": primary["payload"] == repeat["payload"],
                  "archive_equal": primary["archive_sha256"] == repeat["archive_sha256"]}
args.receipt.write_text(json.dumps(rows, indent=2) + "\n", encoding="utf-8")
if not all(row["payload_equal"] for row in rows.values()):
    raise SystemExit("Repeated pack did not reproduce every logical payload. See the receipt for archive differences.")
if args.require_archive_equality and not all(row["archive_equal"] for row in rows.values()):
    raise SystemExit("Repeated pack did not reproduce every archive byte. See the receipt for archive differences.")
print(f"Logical payloads matched for {len(rows)} archives. Byte-identical archives: "
      f"{sum(row['archive_equal'] for row in rows.values())}/{len(rows)}.")
