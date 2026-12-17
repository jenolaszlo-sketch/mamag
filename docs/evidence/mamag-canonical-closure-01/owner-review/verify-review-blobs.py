from hashlib import sha256
from pathlib import PurePosixPath
import re
import subprocess
import sys

revision, directory = sys.argv[1:]


def git(*args):
    return subprocess.check_output(("git", *args))


manifest = git("cat-file", "blob", f"{revision}:{directory}/SHA256SUMS")
entries = {}
for line in manifest.decode("utf-8").splitlines():
    match = re.fullmatch(r"([0-9a-f]{64})  ([A-Za-z0-9_./-]+)", line)
    if not match:
        raise SystemExit("Malformed SHA-256 manifest line")
    digest, filename = match.groups()
    path = PurePosixPath(filename)
    if path.is_absolute() or ".." in path.parts or filename in entries:
        raise SystemExit("Wrong or repeated SHA-256 manifest path")
    entries[filename] = digest

files = git("ls-tree", "-r", "--name-only", "-z", revision, "--", directory).decode("utf-8").split("\0")
expected = {f"{directory}/{filename}" for filename in entries} | {f"{directory}/SHA256SUMS"}
if set(filter(None, files)) != expected:
    raise SystemExit("Committed evidence inventory does not match the SHA-256 manifest")

for filename, digest in entries.items():
    data = git("cat-file", "blob", f"{revision}:{directory}/{filename}")
    if sha256(data).hexdigest() != digest:
        raise SystemExit(f"Committed SHA-256 digest differs: {filename}")
print(f"Verified {len(entries)} committed SHA-256 entries.")
