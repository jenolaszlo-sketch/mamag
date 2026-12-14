from hashlib import file_digest
import json
from pathlib import Path
import re
import sys
from zipfile import ZIP_DEFLATED, ZipFile

root, destination = (Path(arg) for arg in sys.argv[1:3])
latest = root / sys.argv[3]
if destination.exists():
    raise SystemExit(f"Evidence destination already exists: {destination}")
destination.mkdir(parents=True)

core = (
    "charter.md", "deliverable-index.md", "execution-ledger.md", "admission.md", "recoverability.json",
    "workstation-preflight-dec14-normalized.json", "workstation-preflight-resume.json", "predecessor-local-preflight.json", "terminal-report.md", "qualification.md",
    "declared-projects-and-dependencies.json", "ecosystem-dependency-inventory.json", "ecosystem-decisions.md",
    "mutation-distribution-admission.md", "workflow-abstractions-compatibility.json", "proposed-package-availability.json",
    "identity-and-state-inventory.md", "residual-identities.md", "repository-restructure-ledger.json",
    "public-api-projection.json", "migration.md", "durable-predecessor.json", "pilandok-baseline.json",
    "candidate-preservation-latest.json", "compare-successor-tests.py", "verify-restore-snapshot.py",
    "compare-public-api.py", "Verify-CommissionPreservation.ps1", "fixture-reference-inspection.json",
    "phase-e-source-reconciliation-projected.json", "phase-e-ubuntu-sourcelink.json",
    "phase-g-platform-package-delta.json", "qualification-notes.md", "render-review.py", "prepare-owner-review.py",
    "Inspect-PackagedAssemblies.ps1", "compare-platform-packages.py", "verify-review-blobs.py", "verify-durable-receipts.py",
)
private_data = re.compile(r"(?i)github_pat_[A-Za-z0-9_]{20,}|ghp_[A-Za-z0-9]{20,}|-----BEGIN (?:OPENSSH |RSA |EC )?PRIVATE KEY-----|[A-Z]:[\\/](?:Users[\\/]|temp[\\/])")


def copy_text(source, target):
    content = source.read_text(encoding="utf-8-sig")
    if private_data.search(content):
        raise ValueError(f"Review potentially private text in {source.name}")
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_bytes(content.encode("utf-8"))


for name in core:
    copy_text(root / name, destination / name)
for name in ("hosted-audit-verification", "hosted-artifact-list", "hosted-package-parity", "hosted-run", "hosted-test-parity", "restore-delta"):
    copy_text(root / "phase-b" / f"{name}.json", destination / "phase-b" / f"{name}.json")
earlier = root / "run-49231052779"
for name in ("hosted-run.json", "hosted-artifacts.json", "hosted-audit-verification.json",
             "successor-test-reconciliation.json", "successor-restore-snapshot.json"):
    copy_text(earlier / name, destination / "passing-hosted-predecessor" / name)
for path in sorted(root.glob("phase-*-checkpoint.json")) + sorted(root.glob("phase-*-ci.json")):
    copy_text(path, destination / "checkpoints" / path.name)
for name in ("hosted-run.json", "hosted-artifacts.json", "hosted-audit-verification.json",
             "successor-test-reconciliation.json", "successor-restore-snapshot.json",
             "final-platform-package-delta.json", "windows-clr-identities.json", "ubuntu-clr-identities.json",
             "durable-raw-reconciliation.json"):
    path = latest / name
    if path.exists():
        copy_text(path, destination / "hosted" / name)

admitted_receipts = {"package-identity.json", "package-reproducibility.json", "package-sourcelink.json", "result.json",
                    "consumer-assembly-proof.json", "source-assembly-proof.json", "qualification.json"}
for child in sorted((latest / "hosted").rglob("*.json")):
    archive = child.relative_to(latest / "hosted")
    select = child.name in admitted_receipts or (archive.parts[0].startswith("mamag-pilandok-") and child.name in {"net8.0.json", "net10.0.json"})
    if select:
        copy_text(child, destination / "hosted/receipts" / archive)

raw = []
for child in sorted((latest / "hosted").rglob("*")):
    if not child.is_file():
        continue
    path = child.relative_to(latest / "hosted")
    recovery = path.parts[0].startswith("mamag-durable-migration-") and child.suffix in {".db", ".log", ".json", ".txt"}
    if child.suffix in {".trx", ".xml"} or recovery:
        raw.append((path.as_posix(), child))
if raw:
    with ZipFile(destination / "hosted/retained-verification-receipts.zip", "x", compression=ZIP_DEFLATED, compresslevel=7) as bundle:
        for name, child in raw:
            data = child.read_bytes()
            if child.suffix != ".db" and re.search(rb"github_pat_|ghp_[A-Za-z0-9]{20,}|-----BEGIN (?:OPENSSH |RSA |EC )?PRIVATE KEY-----", data):
                raise ValueError(f"Review potentially private text in {name}")
            bundle.writestr(name, data)

logs = sorted(set(root.glob("phase-*.log")) | set(latest.glob("job-*.log")))
raw_hashes = []
for log in logs:
    with log.open("rb") as stream:
        raw_hashes.append({"file": log.name, "bytes": log.stat().st_size, "sha256": file_digest(stream, "sha256").hexdigest()})
(destination / "hosted-raw-log-index.json").write_bytes((json.dumps(raw_hashes, indent=2) + "\n").encode("utf-8"))

paths = sorted(path for path in destination.rglob("*") if path.is_file())
manifest = destination / "SHA256SUMS"
with manifest.open("xb") as output:
    for path in paths:
        with path.open("rb") as stream:
            sha = file_digest(stream, "sha256").hexdigest()
        output.write(f"{sha}  {path.relative_to(destination).as_posix()}\n".encode("utf-8"))
with manifest.open("rb") as stream:
    print(f"Sealed {len(paths)} files. Manifest SHA-256 {file_digest(stream, 'sha256').hexdigest()}")
