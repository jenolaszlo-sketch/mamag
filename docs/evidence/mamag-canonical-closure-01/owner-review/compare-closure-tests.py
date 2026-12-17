"""Reconcile exact test populations, including deliberate platform skips."""

from collections import Counter
import json
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

TRX = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
PLATFORMS = ("ubuntu-latest", "windows-latest")
FRAMEWORKS = ("net8.0", "net10.0")
LANGUAGE = "Mamag.Language.Tests.WorkflowGroupDefinitionTests"
SQLITE = "Mamag.Runtime.Sqlite.Tests.DatabaseConstraintTests"
RETRY = "Mamag.Runtime.Tests.RetryPolicyBoundaryTests"
WITNESSES = {
    (LANGUAGE, "Directory_store_reads_and_accepts_duplicate_while_a_peer_holds_delete_access"): "windows-latest",
    (LANGUAGE, "Cancelled_definition_write_neither_publishes_nor_changes_durable_bytes"): None,
    (LANGUAGE, "Directory_store_refuses_publication_when_the_filesystem_rejects_hard_links"): "ubuntu-latest",
    (SQLITE, "Cancel_after_native_open_retires_connection_and_preserves_committed_database"): None,
    (RETRY, "Null_failures_are_rejected_and_unfiltered_failures_can_retry"): None,
    (RETRY, "Validation_accepts_exact_boundaries_and_identifies_invalid_settings"): None,
    (RETRY, "Default_backoff_grows_until_the_explicit_delay_cap"): None,
}


def load(root):
    cases = Counter()
    files = sorted(root.rglob("*.trx"))
    for path in files:
        tree = ET.parse(path)
        definitions = {}
        for definition in tree.findall(".//t:UnitTest", TRX):
            method = definition.find("t:TestMethod", TRX).attrib
            framework, assembly = method["codeBase"].replace("\\", "/").rsplit("/", 2)[-2:]
            definitions[definition.get("id")] = (framework, assembly.lower(), method["className"], method["name"])
        rows = tree.findall(".//t:UnitTestResult", TRX)
        counters = tree.find(".//t:ResultSummary/t:Counters", TRX)
        if counters is None or int(counters.get("total")) != len(rows):
            raise ValueError(f"TRX counters disagree: {path}")
        for row in rows:
            cases[(*definitions[row.get("testId")], row.get("testName"), row.get("outcome"))] += 1
    return cases, len(files)


def pairs(counts):
    return [[*case, multiplicity] for case, multiplicity in sorted(counts.items())]


def main():
    baseline, candidate, output = (Path(arg) for arg in sys.argv[1:])
    report = {}
    for platform in PLATFORMS:
        for stage, artifact, count in (("source", "mamag-qualification", 3833), ("consumer", "mamag-consumers", 32)):
            old, old_files = load(baseline / f"{artifact}-{platform}")
            new, new_files = load(candidate / f"{artifact}-{platform}")
            added, lost = new - old, old - new
            observed = {(row[0], row[2], row[3], row[5]) for row, n in added.items() if n == 1}
            expected = {
                (tfm, cls, method, "Passed" if requirement in (None, platform) else "NotExecuted")
                for tfm in FRAMEWORKS for (cls, method), requirement in WITNESSES.items()
            } if stage == "source" else set()
            passed = sum(n for row, n in new.items() if row[-1] == "Passed")
            recognized = observed == expected and added.total() == len(expected)
            report[f"{platform}/{stage}"] = {
                "status": "NOT EXECUTED" if not new_files else "passed" if old.total() == count and recognized and not lost else "failed",
                "baseline_files": old_files, "successor_files": new_files,
                "baseline_tests": old.total(), "successor_tests": new.total(), "successor_passed": passed,
                "lost_or_changed": pairs(lost), "new_or_changed": pairs(added),
                "not_passed": pairs(Counter({case: n for case, n in new.items() if case[-1] != "Passed"})),
            }
    output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    for cell, row in report.items():
        print(f"{cell}: {row['status']}; {row['successor_passed']}/{row['successor_tests']} tests passed")


if __name__ == "__main__":
    main()
