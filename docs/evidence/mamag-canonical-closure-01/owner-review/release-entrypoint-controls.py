"""Run the normal release verifier on complete package sets with one fault each."""

import json
from pathlib import Path
from shutil import copyfile
import subprocess
import sys
from zipfile import ZipFile


def copy_archive(original, path, transform, added):
    with ZipFile(original) as source, ZipFile(path, 'x') as changed:
        for info in source.infolist():
            data = transform(info.filename, source.read(info.filename))
            changed.writestr(info, data)
        if added:
            changed.writestr('buildTransitive/unexpected.targets', b'<Project />')


def main():
    verifier, archives, build_receipt, manifest, scratch, output = (Path(arg).resolve() for arg in sys.argv[1:])
    record = json.loads(manifest.read_bytes())
    runtime = f'Mamag.Runtime.{record["version"]}'
    sqlite = f'Mamag.Runtime.Sqlite.{record["version"]}'
    runtime_dll = 'lib/net8.0/Mamag.Runtime.dll'
    runtime_pdb = 'lib/net8.0/Mamag.Runtime.pdb'
    with ZipFile(archives / f'{sqlite}.snupkg') as symbols:
        wrong_pdb = symbols.read('lib/net8.0/Mamag.Runtime.Sqlite.pdb')
    symbols_name = f'{runtime}.snupkg'
    package_name = f'{runtime}.nupkg'
    command = [sys.executable, '-B', str(verifier), '--manifest', str(manifest),
               '--qualified-assemblies', str(build_receipt), '--commit', record['commit'],
               '--run', str(record['run']), '--attempt', str(record['attempt'])]
    if subprocess.run([*command, '--packages', str(archives)], capture_output=True).returncode:
        raise ValueError('The unmodified package set did not pass the normal release entry point.')
    scratch.mkdir()
    all_files = {file.name: file for file in archives.iterdir() if file.suffix in {'.nupkg', '.snupkg'}}
    results = []
    faults = (
        ('missing-archive', symbols_name, 'Artifact set differs'),
        ('changed-member', package_name, 'differs from the qualified build output'),
        ('wrong-symbol', symbols_name, 'differs from the qualified build output'),
        ('dependency-metadata', package_name, 'dependency closure differs'),
        ('unexpected-build-asset', package_name, 'archive members differ'),
    )
    for fault, affected, expected in faults:
        case = scratch / fault
        case.mkdir()

        def transform(entry, data):
            if fault == 'changed-member' and entry == runtime_dll:
                literal = b'IsRetryable\x00'
                if data.count(literal) != 1:
                    raise ValueError('Could not isolate the public member name.')
                return data.replace(literal, b'NoRetryable\x00')
            if fault == 'wrong-symbol' and entry == runtime_pdb:
                return wrong_pdb
            if fault == 'dependency-metadata' and entry == 'Mamag.Runtime.nuspec':
                from xml.etree import ElementTree as ET
                spec = ET.fromstring(data)
                dependency = spec.find('.//{*}dependency')
                dependency.set('version', '[0.0.1]')
                return ET.tostring(spec, encoding='utf-8', xml_declaration=True)
            return data

        for name, file in all_files.items():
            if name != affected:
                copyfile(file, case / name)
            elif fault != 'missing-archive':
                copy_archive(file, case / name, transform, fault == 'unexpected-build-asset')
        result = subprocess.run([*command, '--packages', str(case)], capture_output=True, text=True)
        outcome = {'control': fault, 'archive': affected, 'exit': result.returncode,
                   'observed_reason': result.stderr.splitlines()[-1] if result.stderr else ''}
        if result.returncode == 0 or expected not in outcome['observed_reason']:
            raise ValueError(f'Fault did not receive expected rejection: {outcome}')
        results.append(outcome)
    output.write_text(json.dumps({'commit': record['commit'], 'run': record['run'], 'controls': results}, indent=2) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
