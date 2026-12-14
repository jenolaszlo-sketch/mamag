import json
from pathlib import Path
import re
import subprocess
import sys

repo = Path(sys.argv[1])
base = sys.argv[2]
ledger = json.loads(Path(sys.argv[3]).read_text(encoding="utf-8-sig"))
roots = {
    "Penghou.Fuwen.Baize": "Mamag.Language.Inference.Baize",
    "Penghou.Fuwen.Compiler": "Mamag.Language.Compiler",
    "Penghou.Fuwen.Zhinu": "Mamag.Language.Runtime",
    "Penghou.Fuwen": "Mamag.Language",
    "Penghou.Zhinu": "Mamag.Runtime",
}
prefix = re.compile("|".join(re.escape(key) for key in roots))
declaration = re.compile(r"\bAddZhinu(?=[A-Za-z_(])")
literal = re.compile(r'("(?:[^"\\]|\\.)*")')


def project(text):
    spans = literal.split(text)
    for index in range(0, len(spans), 2):
        spans[index] = prefix.sub(lambda match: roots[match.group()], spans[index])
        spans[index] = declaration.sub("AddMamag", spans[index])
    return "".join(spans)


rows = []
for path in ledger["moves"]:
    if not Path(path["from"]).name.startswith("PublicAPI."):
        continue
    predecessor = subprocess.check_output(
        ["git", "-C", str(repo), "show", f"{base}:{path['from']}"],
        encoding="utf-8-sig",
    ).splitlines()
    current = (repo / path["to"]).read_text(encoding="utf-8-sig").splitlines()
    expected = {project(line) for line in predecessor if line.strip()}
    actual = {line for line in current if line.strip()}
    rows.append({**path, "predecessor_entries": len(expected), "candidate_entries": len(actual),
                 "removed_after_projection": sorted(expected - actual),
                 "added_after_projection": sorted(actual - expected)})

print(json.dumps({"baseline": base, "baselines": rows}, indent=2))
