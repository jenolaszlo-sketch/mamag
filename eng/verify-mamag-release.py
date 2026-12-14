"""Verify the complete unsigned Mamag release candidate from canonical CI."""

import argparse
from copy import deepcopy
from graphlib import TopologicalSorter
import hashlib
from io import BytesIO
import json
from pathlib import Path, PurePosixPath
import re
from shutil import copyfile
from tempfile import TemporaryDirectory
from zipfile import ZipFile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
REPOSITORY = 'jenolaszlo-sketch/mamag'
REPOSITORY_URL = 'https://github.com/' + REPOSITORY
FRAMEWORKS = {'net8.0', 'net10.0'}
OPC_MEMBERS = {'[Content_Types].xml', '_rels/.rels', 'package/services/metadata/core-properties/nuget.psmdcp'}


def require(condition, description):
    if not condition:
        raise ValueError(description)


def inventory(directory, products, version):
    expected = {f'{product}.{version}.{suffix}' for product in products for suffix in ('nupkg', 'snupkg')}
    actual = {file.name for file in directory.iterdir() if file.is_file() and file.suffix in {'.nupkg', '.snupkg'}}
    require(actual == expected, f'Artifact set differs, missing {sorted(expected - actual)}, unexpected {sorted(actual - expected)}')


def package_metadata(zip_file, product, version, commit):
    names = zip_file.namelist()
    require(len(names) == len(set(name.casefold() for name in names)), 'Duplicate ZIP member')
    require(not any(PurePosixPath(name).is_absolute() or '..' in Path(name).parts or '\\' in name for name in names),
            'Invalid ZIP member path')
    require('.signature.p7s' not in names, 'Expected unmodified unsigned candidate archives')
    spec, = (name for name in names if name.endswith('.nuspec'))
    metadata = ET.fromstring(zip_file.read(spec)).find('{*}metadata')
    require(metadata.findtext('{*}id') == product and metadata.findtext('{*}version') == version, 'Package identity differs')
    repository = metadata.find('{*}repository')
    require(repository is not None and repository.get('type') == 'git' and repository.get('commit') == commit
            and repository.get('url') == REPOSITORY_URL, 'Package source differs')
    require(zip_file.testzip() is None, 'ZIP member CRC failure')
    return metadata


def groups(metadata, container, item, value):
    result = {}
    parents = metadata.findall(f'{{*}}{container}')
    require(len(parents) <= 1, f'Duplicate {container} element')
    if not parents:
        return result
    for group in parents[0]:
        require(group.tag.rsplit('}', 1)[-1] == 'group', f'Unexpected ungrouped {container} entry')
        framework = group.attrib['targetFramework']
        require(framework not in result, 'Duplicate framework group')
        element = 'dependency' if value else 'frameworkReference'
        require(all(node.tag.rsplit('}', 1)[-1] == element for node in group), f'Unexpected {container} group member')
        pairs = [(node.attrib[item], node.attrib[value] if value else None) for node in group]
        require(len(pairs) == len(dict(pairs)), 'Duplicate dependency or framework reference')
        result[framework] = dict(pairs) if value else sorted(key for key, _ in pairs)
    return result


def file_hashes(path):
    data = path.read_bytes()
    return {'file': path.name, 'bytes': len(data), 'sha256': hashlib.sha256(data).hexdigest(),
            'sha512': hashlib.sha512(data).hexdigest()}


def verify_qualified_file(archive, product, entry, qualified):
    actual = hashlib.sha256(archive.read(entry)).hexdigest()
    require(actual == qualified.get(f'{product}/{entry}'), f'{product} {entry} differs from the qualified build output')


def verify_members(names, product, symbols):
    expected = OPC_MEMBERS | {f'{product}.nuspec'}
    extensions = ('pdb',) if symbols else ('dll', 'xml')
    expected.update(f'lib/{tfm}/{product}.{extension}' for tfm in FRAMEWORKS for extension in extensions)
    if not symbols:
        expected.update({'LICENSE', 'README.md'})
    require(set(names) == expected, f'{product} archive members differ: unexpected {sorted(set(names) - expected)}, '
            f'missing {sorted(expected - set(names))}')


def verify_dependencies(metadata, product, contract):
    dependencies = groups(metadata, 'dependencies', 'id', 'version')
    framework_references = groups(metadata, 'frameworkReferences', 'name', None)
    require(set(dependencies) == FRAMEWORKS and dependencies == contract['dependencies'], f'{product} dependency closure differs')
    require(framework_references == contract['framework_references'], f'{product} framework references differ')
    return dependencies, framework_references


def inspect(directory, version, commit, contracts, qualified):
    inventory(directory, contracts, version)
    expected_outputs = {f'{product}/lib/{tfm}/{product}.{extension}' for product in contracts
                        for tfm in FRAMEWORKS for extension in ('dll', 'pdb')}
    require(set(qualified) == expected_outputs, 'Qualified managed output and symbol set differs')
    license_bytes = (ROOT / 'LICENSE').read_bytes().replace(b'\r\n', b'\n')
    products = {}
    internal_edges = {}
    for product, contract in sorted(contracts.items()):
        path = directory / f'{product}.{version}.nupkg'
        symbols = path.with_suffix('.snupkg')
        with ZipFile(path) as archive:
            metadata = package_metadata(archive, product, version, commit)
            verify_members(archive.namelist(), product, symbols=False)
            license_tag = metadata.find('{*}license')
            require(license_tag is not None and license_tag.get('type') == 'expression' and license_tag.text == 'Apache-2.0',
                    f'{product} license expression differs')
            require(archive.read('LICENSE').replace(b'\r\n', b'\n') == license_bytes, f'{product} license text differs')
            require(metadata.findtext('{*}readme') == 'README.md' and archive.read('README.md'), f'{product} readme absent')
            dependencies, framework_references = verify_dependencies(metadata, product, contract)
            for tfm in sorted(FRAMEWORKS):
                verify_qualified_file(archive, product, f'lib/{tfm}/{product}.dll', qualified)
            internal_edges[product] = {dependency for deps in dependencies.values() for dependency in deps if dependency in contracts}
        with ZipFile(symbols) as archive:
            package_metadata(archive, product, version, commit)
            verify_members(archive.namelist(), product, symbols=True)
            expected_symbols = {f'lib/{tfm}/{product}.pdb' for tfm in FRAMEWORKS}
            for entry in sorted(expected_symbols):
                verify_qualified_file(archive, product, entry, qualified)
        products[product] = {'package': file_hashes(path), 'symbols': file_hashes(symbols), 'dependencies': dependencies,
                             'framework_references': framework_references}
    order = list(TopologicalSorter({product: sorted(deps) for product, deps in internal_edges.items()}).static_order())
    return products, order


def verify_manifest(manifest, actual):
    for field in ('schemaVersion', 'repository', 'commit', 'run', 'attempt', 'version', 'canonicalRunner', 'publicationOrder',
                  'publicApiBaselines', 'qualifiedAssembliesSha256'):
        require(manifest.get(field) == actual[field], f'Release manifest {field} differs')
    require(manifest.get('packages') == actual['packages'], 'Release manifest does not describe the complete verified package and symbol hashes')


def controls(manifest, directory, qualified, contracts):
    mutations = {
        'wrong-source-commit': lambda doc: doc.update(commit='0' * 40),
        'wrong-workflow-run': lambda doc: doc.update(run=doc['run'] + 1),
        'missing-package': lambda doc: doc['packages'].pop('Mamag.Language.Compiler'),
        'tampered-package-digest': lambda doc: doc['packages']['Mamag.Runtime']['package'].update(sha256='0' * 64),
        'missing-symbol': lambda doc: doc['packages']['Mamag.Runtime']['symbols'].clear(),
        'invalid-publication-order': lambda doc: doc['publicationOrder'].reverse(),
    }
    results = []
    for name, mutate in mutations.items():
        tampered = deepcopy(manifest)
        mutate(tampered)
        try:
            verify_manifest(tampered, manifest)
        except ValueError as error:
            results.append({'control': name, 'detected': True, 'reason': str(error)})
        else:
            raise ValueError(f'Undetected release negative control: {name}')
    def expect_rejection(name, verify):
        try:
            verify()
        except ValueError as error:
            results.append({'control': name, 'detected': True, 'reason': str(error)})
        else:
            raise ValueError(f'Undetected release artifact control: {name}')

    product = 'Mamag.Runtime'
    other_product = 'Mamag.Runtime.Sqlite'
    version = manifest['version']
    entry = f'lib/net8.0/{product}.dll'
    with ZipFile(directory / f'{product}.{version}.nupkg') as archive:
        data = archive.read(entry)
        metadata = package_metadata(archive, product, version, manifest['commit'])
        names = archive.namelist()
    old_member = b'IsRetryable\x00'
    require(data.count(old_member) == 1, 'Expected one RetryPolicy.IsRetryable metadata string for the API control')
    symbol = f'lib/net8.0/{product}.pdb'
    with ZipFile(directory / f'{other_product}.{version}.snupkg') as archive:
        same_commit_symbol = archive.read(f'lib/net8.0/{other_product}.pdb')
    for name, file, payload in (
            ('packaged-public-member-changed', entry, data.replace(old_member, b'NoRetryable\x00')),
            ('same-source-symbol-swapped', symbol, same_commit_symbol)):
        changed = BytesIO()
        with ZipFile(changed, 'w') as archive:
            archive.writestr(file, payload)
        with ZipFile(changed) as archive:
            expect_rejection(name, lambda: verify_qualified_file(archive, product, file, qualified))
    dependency = metadata.find('{*}dependencies/{*}group/{*}dependency')
    require(dependency is not None, 'Expected a dependency in the runtime package for the dependency control')
    dependency.set('version', '[0.0.1]')
    expect_rejection('packaged-dependency-altered', lambda: verify_dependencies(metadata, product, contracts[product]))
    expect_rejection('unexpected-build-transitive-file', lambda: verify_members([*names, 'buildTransitive/extra.targets'], product, symbols=False))
    with TemporaryDirectory(prefix='mamag-release-control-') as temporary:
        incomplete = Path(temporary)
        omitted = f'{product}.{version}.snupkg'
        for package in manifest['packages'].values():
            for key in ('package', 'symbols'):
                name = package[key]['file']
                if name != omitted:
                    copyfile(directory / name, incomplete / name)
        expect_rejection('physical-symbol-archive-absent', lambda: inventory(incomplete, contracts, version))
    return results


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--packages', type=Path, required=True)
    parser.add_argument('--manifest', type=Path, required=True)
    parser.add_argument('--qualified-assemblies', type=Path, required=True)
    parser.add_argument('--commit', required=True)
    parser.add_argument('--run', type=int, required=True)
    parser.add_argument('--attempt', type=int, required=True)
    parser.add_argument('--create', action='store_true')
    parser.add_argument('--controls', type=Path)
    args = parser.parse_args()
    require(bool(re.fullmatch(r'[0-9a-f]{40}', args.commit)) and args.run > 0 and args.attempt > 0, 'Invalid release source or run identity')
    version = ET.parse(ROOT / 'Directory.Build.props').findtext('.//Version')
    contract = json.loads((ROOT / 'eng/release-package-contract.json').read_text(encoding='utf-8'))
    receipt_bytes = args.qualified_assemblies.read_bytes()
    receipt = json.loads(receipt_bytes)
    require(receipt.get('schemaVersion') == 1 and (receipt.get('commit'), receipt.get('run'), receipt.get('attempt'))
            == (args.commit, args.run, args.attempt), 'Qualified managed build source or run differs')
    qualified = receipt['files']
    products, order = inspect(args.packages, version, args.commit, contract, qualified)
    public_api = {}
    for product in products:
        for path in sorted((ROOT / 'src' / product).glob('PublicAPI.*.txt')):
            public_api[f'{product}/{path.name}'] = hashlib.sha256(path.read_bytes().replace(b'\r\n', b'\n')).hexdigest()
    require(len(public_api) == 22, 'Expected both analyzer baselines for all eleven managed packages')
    actual = {'schemaVersion': 1, 'repository': REPOSITORY, 'commit': args.commit, 'run': args.run,
              'attempt': args.attempt, 'version': version, 'canonicalRunner': 'ubuntu-26.04/linux-x64',
              'publicationOrder': order, 'packages': products, 'publicApiBaselines': public_api,
              'qualifiedAssembliesSha256': hashlib.sha256(receipt_bytes).hexdigest()}
    if args.create:
        with args.manifest.open('x', encoding='utf-8', newline='\n') as output:
            json.dump(actual, output, indent=2)
            output.write('\n')
    verify_manifest(json.loads(args.manifest.read_text(encoding='utf-8')), actual)
    if args.controls:
        args.controls.write_text(json.dumps(controls(actual, args.packages, qualified, contract), indent=2) + '\n', encoding='utf-8')
    print(f'Verified {len(products)} packages, matching symbols and a dependency-ordered release manifest.')


if __name__ == '__main__':
    main()
