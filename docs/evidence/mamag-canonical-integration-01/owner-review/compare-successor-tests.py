from collections import Counter
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

namespace = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
prefixes = {
    "penghou.fuwen.baize": "Mamag.Language.Inference.Baize",
    "penghou.fuwen.compiler": "Mamag.Language.Compiler",
    "penghou.fuwen.zhinu": "Mamag.Language.Runtime",
    "penghou.fuwen": "Mamag.Language",
    "penghou.zhinu": "Mamag.Runtime",
}
prefix = re.compile("|".join(re.escape(key) for key in prefixes), re.I)
method_migrations = {
    "AddZhinuStep_RejectsDuplicateKeyAndContract": "AddMamagStep_RejectsDuplicateKeyAndContract",
    "AddZhinuInstrumentation_RegistersProvidersWithoutExporter": "AddMamagInstrumentation_RegistersProvidersWithoutExporter",
}


def project(name):
    return prefix.sub(lambda match: prefixes[match.group().lower()], name)


def cases(directory, predecessor):
    result = Counter()
    files = sorted(directory.rglob("*.trx"))
    for path in files:
        tree = ET.parse(path)
        definitions = {}
        for definition in tree.findall(".//t:UnitTest", namespace):
            method = definition.find("t:TestMethod", namespace).attrib
            framework, assembly = method["codeBase"].replace("\\", "/").rsplit("/", 2)[-2:]
            definitions[definition.attrib["id"]] = (
                framework.lower(), project(assembly).lower() if predecessor else assembly.lower(),
                project(method["className"]) if predecessor else method["className"],
                method_migrations.get(method["name"], method["name"]) if predecessor else method["name"],
            )
        results = tree.findall(".//t:UnitTestResult", namespace)
        counters = tree.find(".//t:ResultSummary/t:Counters", namespace)
        if counters is None or int(counters.attrib["total"]) != len(results):
            raise ValueError(f"TRX counters disagree: {path}")
        for row in results:
            display = row.attrib["testName"]
            if predecessor:
                name, separator, arguments = display.partition("(")
                name = project(name)
                for old, new in method_migrations.items():
                    if name.endswith("." + old) or name == old:
                        name = name[:-len(old)] + new
                display = name + separator + arguments
            result[(*definitions[row.attrib["testId"]], display, row.attrib["outcome"])] += 1
    return result, len(files)


def details(counter):
    return [[*case, multiplicity] for case, multiplicity in sorted(counter.items())]


baseline, successor, output = (Path(arg) for arg in sys.argv[1:])
report = {}
for platform in ("ubuntu-latest", "windows-latest"):
    for stage, predecessor_name, successor_name in (
        ("source", "mamag-qualification", "mamag-qualification"),
        ("consumer", "mamag-fuwen-consumer", "mamag-consumers"),
    ):
        old, old_files = cases(baseline / f"{predecessor_name}-{platform}", True)
        new, new_files = cases(successor / f"{successor_name}-{platform}", False)
        additions = new - old
        losses = old - new
        nonpassing = Counter({case: n for case, n in new.items() if case[-1] != "Passed"})
        witnesses = {"Runtime_and_activity_contracts_keep_the_historical_wire_name",
                     "Nested_framework_arguments_keep_owned_historical_assembly_identity",
                     "Retry_policies_recognize_both_current_and_persisted_exception_names"}
        expected = 6 if stage == "source" else 0
        recognized = all(case[2] == "Mamag.Runtime.Tests.ContractTypeIdentityTests" and case[3] in witnesses
                         and case[-1] == "Passed" and n == 1 for case, n in additions.items())
        report[f"{platform}/{stage}"] = {
            "status": "NOT EXECUTED" if not new_files else
                      "passed" if not losses and not nonpassing and recognized and additions.total() == expected
                               and old.total() == (3827 if stage == "source" else 32) else "failed",
            "baseline_files": old_files, "successor_files": new_files,
            "baseline_cases": old.total(), "successor_cases": new.total(),
            "baseline_missing_or_changed": details(losses), "successor_new_or_changed": details(additions),
            "successor_unsuccessful": details(nonpassing),
        }
output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
for cell, row in report.items():
    print(f"{cell} {row['status']}: {row['successor_cases']} successor cases")
