"""Check the active Mamag solution and the package family without traversing historical records."""

import argparse
import hashlib
import json
from pathlib import Path
import re
from zipfile import ZipFile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
PRODUCTS = {
    "Mamag.Runtime", "Mamag.Runtime.Sqlite", "Mamag.Runtime.Hosting", "Mamag.Runtime.Hosting.AspNetCore",
    "Mamag.Runtime.OpenTelemetry", "Mamag.Runtime.Testing", "Mamag.Runtime.Agents", "Mamag.Language",
    "Mamag.Language.Compiler", "Mamag.Language.Runtime", "Mamag.Language.Inference.Baize",
}
LEGACY = re.compile(r"^Penghou\.(?:Zhinu|Fuwen)(?:\.|$)")
NAMESPACE = re.compile(r"^\s*namespace\s+(Penghou\.(?:Zhinu|Fuwen)(?:\.[\w.]+)?)\b", re.M)
PILANDOK = re.compile(r"^Pilandok(?:\.|$)")
REPOSITORY = "https://github.com/jenolaszlo-sketch/mamag"


def diagnostics(root):
    errors = []
    solution = ET.parse(root / "Mamag.slnx")
    projects = set()
    for item in solution.findall(".//Project"):
        relative = item.attrib["Path"]
        path = root / relative
        if not path.is_file() or path.parent.name != path.stem or LEGACY.match(path.stem):
            errors.append(f"unexpected solution project: {relative}")
            continue
        project = ET.parse(path)
        identity = project.findtext(".//PackageId")
        if project.findtext(".//IsPackable") == "true":
            if identity != path.stem:
                errors.append(f"package/project identity mismatch: {relative}")
            projects.add(identity)
        dependencies = {node.get("Include", "") for node in project.findall(".//PackageReference")}
        if any(LEGACY.match(dependency) for dependency in dependencies):
            errors.append(f"legacy product dependency: {relative}")
        if Path(relative).parts[0] == "src" and any(PILANDOK.match(dependency) for dependency in dependencies):
            errors.append(f"Pilandok production dependency: {relative}")
    if projects != PRODUCTS:
        errors.append("packable solution project inventory differs from the product family")
    for folder in ("src", "tests", "samples"):
        for file in (root / folder).rglob("*.cs"):
            relative = file.relative_to(root)
            if {"bin", "obj"}.intersection(relative.parts):
                continue
            if NAMESPACE.search(file.read_text(encoding="utf-8-sig")):
                errors.append(f"legacy source namespace: {relative}")
    return errors


def metadata(root, directory, commit):
    version = ET.parse(root / "Directory.Build.props").findtext(".//Version")
    result = {}
    for path in sorted(directory.glob("*.nupkg")):
        with ZipFile(path) as archive:
            nuspec, = (name for name in archive.namelist() if name.endswith(".nuspec"))
            meta = ET.fromstring(archive.read(nuspec)).find("{*}metadata")
            identity = meta.findtext("{*}id")
            assert identity in PRODUCTS and identity not in result, identity
            assert meta.findtext("{*}version") == version, identity
            assert meta.findtext("{*}license") == "Apache-2.0", identity
            repo = meta.find("{*}repository").attrib
            assert repo["url"] == REPOSITORY and repo.get("commit") == commit, identity
            dependencies = {dep.attrib["id"] for dep in meta.findall(".//{*}dependency")}
            assert not any(LEGACY.match(dep) or PILANDOK.match(dep) for dep in dependencies), identity
            project = ET.parse(root / "src" / identity / f"{identity}.csproj")
            tfms = (project.findtext(".//TargetFrameworks") or project.findtext(".//TargetFramework")).split(";")
            assert sorted(name for name in archive.namelist() if name.startswith("lib/") and name.endswith(".dll")) == sorted(
                f"lib/{tfm}/{identity}.dll" for tfm in tfms), identity
        symbols = path.with_suffix(".snupkg")
        with ZipFile(symbols) as archive:
            assert any(name.endswith(".pdb") for name in archive.namelist()), identity
        result[identity] = {"package": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
                            "symbols": symbols.name, "symbols_sha256": hashlib.sha256(symbols.read_bytes()).hexdigest(),
                            "frameworks": tfms, "version": version, "repository": repo}
    assert set(result) == PRODUCTS, "package inventory differs"
    return result


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--packages", type=Path)
    parser.add_argument("--commit")
    parser.add_argument("--receipt", type=Path)
    args = parser.parse_args()
    errors = diagnostics(ROOT)
    if errors:
        raise SystemExit("\n".join(errors))
    if args.packages:
        if not args.commit or not args.receipt:
            parser.error("--packages requires --commit and --receipt")
        result = metadata(ROOT, args.packages, args.commit)
        args.receipt.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print("The Mamag solution and requested package identities pass validation.")


if __name__ == "__main__":
    main()
