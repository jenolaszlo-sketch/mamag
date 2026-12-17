"""Compare independent canonical build archives without treating a repeat pack as a rebuild."""

from hashlib import sha256
import json
from pathlib import Path
import sys
from zipfile import ZipFile


def files(root):
    return {path.name: path for path in root.glob('*') if path.suffix in {'.nupkg', '.snupkg'}}


def members(path):
    with ZipFile(path) as archive:
        return {name: sha256(archive.read(name)).hexdigest() for name in archive.namelist()}


def main():
    first, second, output = (Path(arg) for arg in sys.argv[1:])
    left, right = files(first), files(second)
    if len(left) != 22 or set(left) != set(right):
        raise ValueError('Expected the same eleven packages and symbol pairs from both builds.')
    report = {}
    for name in sorted(left):
        old, new = (sha256(path.read_bytes()).hexdigest() for path in (left[name], right[name]))
        changed = []
        if old != new:
            a, b = members(left[name]), members(right[name])
            changed = [member for member in sorted(a.keys() | b.keys()) if a.get(member) != b.get(member)]
        report[name] = {'first_sha256': old, 'second_sha256': new, 'same_bytes': old == new,
                        'changed_members': changed}
    output.write_text(json.dumps(report, indent=2) + '\n', encoding='utf-8')
    print(f'{sum(row["same_bytes"] for row in report.values())}/22 archive byte matches.')


if __name__ == '__main__':
    main()
