"""Seal preserved Mamag closure records and the exact hosted observations."""

from hashlib import sha256
import json
from pathlib import Path
import re
import sys
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

SECRET = re.compile(rb"(?:github_pat_[A-Za-z0-9_]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|-----BEGIN (?:(?:OPENSSH|RSA|EC) )?PRIVATE KEY-----)")
ZIP_TIME = (2026, 12, 14, 0, 0, 0)
CORE = (
    'terminal-review.md', 'terminal-questions.md', 'qualification-matrix.json', 'independent-review.md',
    'admission.md', 'admission-refs.json', 'dependency-and-identity.md', 'execution-location.md',
    'execution-ledger.jsonl', 'mutation-admission.md', 'residual-findings.md', 'packaging.md', 'pilandok-adoption.md',
    'predecessor-reproducibility.json', 'predecessor-managed-reproducibility.json', 'zip-normalizer-offline-control.txt',
    'compare-closure-tests.py', 'verify-restore-snapshot.py', 'verify-durable-receipts.py',
    'reconcile-native-populations.py', 'seal-closure-review.py', 'prepare-qualification-matrix.py', 'verify-review-blobs.py',
    'repository-final.json', 'publication-settings.json', 'proposed-version-registry.json', 'mutation-reconciliation.json',
    'mutation-reconciliation-final.json', 'independent-review-disposition.json',
    'retry-range-controls.json', 'release-artifact-offline-controls.json', 'release-entrypoint-controls.py', 'verify-clean-rebuild.py',
    'release-entrypoint-controls.json', 'workstation-admission.json',
)


def safe_data(path):
    data = path.read_bytes()
    if path.suffix not in {'.db', '.nupkg', '.snupkg'} and SECRET.search(data):
        raise ValueError(f'Potential credential found in {path.name}.')
    return data


def copy_document(source, target):
    data = safe_data(source)
    target.parent.mkdir(parents=True, exist_ok=True)
    with target.open('xb') as receipt:
        receipt.write(data.decode('utf-8-sig').replace('\r\n', '\n').encode('utf-8'))


def retain_run(run, target):
    target.mkdir(parents=True)
    for path in sorted(run.glob('*.json')):
        copy_document(path, target / path.name)
    hosted = run / 'hosted'
    archive_paths = [(path.name, path) for path in sorted(run.glob('job-*.log'))]
    if hosted.is_dir():
        for path in sorted(hosted.rglob('*')):
            if not path.is_file():
                continue
            relative = path.relative_to(hosted)
            if path.suffix in {'.nupkg', '.snupkg'}:
                continue
            if (path.name in {'release-candidate.json', 'release-negative-controls.json', 'release-sourcelink.json',
                              'release-assembly-identities.json', 'package-reproducibility.json',
                              'raw-package-reproducibility.json', 'mamag-filesystem-probe.txt',
                              'release-independent-build.json', 'qualified-assemblies.json', 'release-rebuild-dotnet-info.txt'}):
                copy_document(path, target / 'receipts' / relative)
            archive_paths.append((relative.as_posix(), path))
    write_bundle(target / 'observations.zip', archive_paths)


def write_bundle(path, files):
    with ZipFile(path, 'x') as bundle:
        for name, source in files:
            bundle.writestr(ZipInfo(name, ZIP_TIME), safe_data(source), compress_type=ZIP_DEFLATED, compresslevel=7)


def main():
    root, destination = (Path(arg) for arg in sys.argv[1:3])
    run_names = tuple(sys.argv[3:])
    for name in CORE:
        if not (root / name).is_file():
            raise FileNotFoundError(f'Missing required closure disposition: {name}')
    destination.mkdir(parents=True)
    for name in CORE:
        copy_document(root / name, destination / name)
    for receipt in sorted(root.glob('*-checkpoint.json')) + sorted(root.glob('*-remote.txt')):
        copy_document(receipt, destination / 'checkpoints' / receipt.name)
    for name in run_names:
        retain_run(root / name, destination / 'hosted' / name)
    negative = []
    for directory in ('baseline-49369901760', 'baseline-49371223059', 'residual-before-fix'):
        for path in sorted((root / directory).rglob('*')):
            if path.is_file():
                negative.append((path.relative_to(root).as_posix(), path))
    for path in ('baseline-49369901760.log', 'baseline-49371223059.log', 'residual-before-fix.log'):
        negative.append((path, root / path))
    write_bundle(destination / 'original-unsuccessful-observations.zip', negative)
    manifest = destination / 'SHA256SUMS'
    paths = [path for path in sorted(destination.rglob('*')) if path.is_file()]
    with manifest.open('xb') as output:
        for path in paths:
            output.write(f'{sha256(path.read_bytes()).hexdigest()}  {path.relative_to(destination).as_posix()}\n'.encode())
    independent = {}
    for line in manifest.read_text(encoding='ascii').splitlines():
        digest, relative = line.split('  ', 1)
        if relative in independent or sha256((destination / relative).read_bytes()).hexdigest() != digest:
            raise ValueError(f'Independent manifest verification rejected {relative}.')
        independent[relative] = digest
    if set(independent) != {path.relative_to(destination).as_posix() for path in paths}:
        raise ValueError('Evidence file set differs.')
    print(json.dumps({'entries': len(independent), 'manifest_sha256': sha256(manifest.read_bytes()).hexdigest()}))


if __name__ == '__main__':
    main()
