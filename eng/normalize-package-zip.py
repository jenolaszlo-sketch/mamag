"""Normalize ZIP framing of unsigned NuGet archives without changing members."""

import argparse
from pathlib import Path, PurePosixPath
from zipfile import ZIP_STORED, ZipFile, ZipInfo


def copy_archive(source, target):
    with ZipFile(source) as raw:
        names = raw.namelist()
        canonical_names = {name.casefold() for name in names}
        if '.signature.p7s' in canonical_names or len(names) != len(canonical_names):
            raise ValueError(f'Cannot normalize signed or ambiguous archive: {source.name}')
        for name in names:
            path = PurePosixPath(name)
            if path.is_absolute() or '..' in path.parts or '\\' in name:
                raise ValueError(f'Invalid archive member: {name}')
        with ZipFile(target, 'x', compression=ZIP_STORED) as canonical:
            for name in sorted(names):
                entry = ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
                entry.create_system = 0
                canonical.writestr(entry, raw.read(name))
        with ZipFile(target) as canonical:
            if {name: raw.read(name) for name in names} != {name: canonical.read(name) for name in canonical.namelist()}:
                raise ValueError(f'ZIP normalization changed a member: {source.name}')


parser = argparse.ArgumentParser()
parser.add_argument('source', type=Path)
parser.add_argument('output', type=Path)
args = parser.parse_args()
archives = sorted(path for path in args.source.iterdir() if path.suffix in {'.nupkg', '.snupkg'})
if len(archives) != 22 or sum(path.suffix == '.nupkg' for path in archives) != 11:
    raise SystemExit('Expected eleven unsigned packages and eleven symbol archives')
args.output.mkdir(parents=True, exist_ok=True)
for path in archives:
    copy_archive(path, args.output / path.name)
print(f'Normalized ZIP framing and verified every original member in {len(archives)} archives.')
