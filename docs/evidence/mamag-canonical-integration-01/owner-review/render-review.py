import json
from pathlib import Path
import sys

root = Path(__file__).resolve().parent
run_directory = root / sys.argv[1]


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


run = load(run_directory / "hosted-run.json")
reconciliation = load(run_directory / "successor-test-reconciliation.json")
restore = load(run_directory / "successor-restore-snapshot.json")
audits = load(run_directory / "hosted-audit-verification.json")
archive_root = run_directory / "hosted"
jobs = {job["name"]: job["conclusion"] for job in run["jobs"]}
repo = "https://github.com/jenolaszlo-sketch/mamag"
candidate = run["headSha"]
candidate_url = f"{repo}/commit/{candidate}"
main = "89fc69e35c7d9f8c5335ebba0ad268da7773260b"
os_names = ("ubuntu-latest", "windows-latest")


def rows_for(prefix):
    return [jobs.get(f"{prefix} ({platform})", "NOT EXECUTED") for platform in os_names]


def passing(prefix):
    return rows_for(prefix) == ["success", "success"]


def result(prefix):
    linux, windows = rows_for(prefix)
    return f"Ubuntu {linux}, Windows {windows}"


def test_counts(stage):
    rows = (reconciliation[f"{platform}/{stage}"] for platform in os_names)
    return ", ".join(f"{label} {row['status']} ({row['successor_cases']} cases)"
                     for label, row in zip(("Ubuntu", "Windows"), rows))


audited = restore["complete_two_platform_snapshot"] and not any(job["package_diagnostics"] for job in audits["jobs"])
package_rows = []
for platform in os_names:
    path = archive_root / f"mamag-qualification-{platform}" / "package-reproducibility.json"
    if path.exists():
        rows = list(load(path).values())
        package_rows.append((platform, len(rows), sum(row["payload_equal"] for row in rows), sum(row["archive_equal"] for row in rows)))
package_summary = ", ".join(f"{platform} {same}/{total} logical payloads and {binary}/{total} byte-identical ZIP containers"
                            for platform, total, same, binary in package_rows) or "No final package repeat receipts."
platform_delta = run_directory / "final-platform-package-delta.json"
if platform_delta.exists():
    platform_rows = list(load(platform_delta).values())
    identical_payloads = sum(not (row["only_ubuntu"] or row["only_windows"] or row["changed_payload"]) for row in platform_rows)
    cross_platform = f"The exact candidate had {identical_payloads}/{len(platform_rows)} identical logical payloads across the two runner operating systems."
else:
    cross_platform = "The previous equivalent packaging checkpoint showed different logical payload bytes on Windows and Ubuntu. Binary reproducibility across OSes remains unestablished."

migration_results = [
    (platform, framework, path)
    for platform in os_names for framework in ("net8.0", "net10.0")
    for path in (archive_root / f"mamag-durable-migration-{platform}").rglob("result.json")
    if path.parent.name == framework and load(path)["status"] == "passed"
]
durable_qualified = passing("durable-migration") and len(migration_results) == 4
durable = ("All four OS and framework cells resumed the genuine predecessor database and plan, rejected a different plan and recovered the cold backup with the predecessor binaries."
           if durable_qualified else "Full predecessor database, plan, rejection and rollback coverage remains incomplete for this candidate.")
source = test_counts("source")
consumer = test_counts("consumer")
consumer_match = all(reconciliation[f"{os}/consumer"]["status"] == "passed" for os in os_names)

matrix = [
    ("Clean restore, release build and formatting", result("build")),
    ("Source regression and exact predecessor population", source),
    ("Isolated Mamag consumers and exact predecessor population", consumer),
    ("Candidate package metadata, runtime closure and Source Link", result("build")),
    ("Portable PDB and managed assembly identity", "Two-platform package receipts and independent archive inspection." if passing("build") else "Partial."),
    ("Same-run packaging reproducibility", package_summary),
    ("Cross-platform archive comparison", cross_platform),
    ("Stable dependency, comprehensive audit and .NET 8 remediation", "Verified in final hosted source restore graphs and job logs." if audited else "Final comprehensive verification remains incomplete."),
    ("Durable database, plan, rejection and rollback", f"{result('durable-migration')}. {durable}"),
    ("Published Pilandok package closure and type loading", result("pilandok-baseline")),
    ("Whole Pilandok source migration", "NOT EXECUTED. Separate downstream qualification."),
    ("Native Penghou baseline, native negative controls, survivor and before/after evidence", "NOT EXECUTED. Qualified archive could not be retrieved."),
    ("Mandatory local Windows servicing suite", "NOT EXECUTED. The latest workstation preflight denied projected C: reserve and physical memory for the registered heavy Windows run."),
    ("Supplemental WSL package qualification", "Historical .NET 8 apphost failure remains recorded as MSB3030."),
]
q = ["# Final qualification matrix", "", f"Candidate `{candidate}`. [Hosted run]({run['url']})", "", "| Gate | Recorded result |", "| --- | --- |"]
q.extend(f"| {name} | {value} |" for name, value in matrix)
q.extend(["", (root / "qualification-notes.md").read_text(encoding="utf-8").rstrip(), ""])
(root / "qualification.md").write_bytes("\n".join(q).encode("utf-8"))

dispositions = [
    ("Predecessor closure", "B", "Both admitted. Required local Windows remains unexecuted."),
    ("Dependency reconciliation", "A" if audited else "B", "Stable Workflow.Abstractions selected. Exact versions and dependency decisions are sealed."),
    ("Mutation-tool adoption", "C", "Exact Penghou preview.5 archive unavailable. No native Mamag campaign was run."),
    ("Test-quality remediation", "B", "Durable identity and retry witnesses added. Native efficacy and survivors remain unmeasured."),
    ("Product identity consolidation", "B", "Unified solution, eleven descriptive packages and new CLR roots. Historical public source symbols and release tooling remain."),
    ("Durable-state compatibility", "A" if durable_qualified else "C", durable),
    ("Package distribution readiness", "B" if passing("build") and consumer_match else "C", "Source Link and logical repeat packaging qualified in the observed scope. Archive and OS reproducibility and release tooling remain open."),
    ("Downstream interoperability", "B" if passing("pilandok-baseline") else "C", "The published preview retains its historical dependency closure. The migration specification needs downstream source qualification."),
    ("Canonical integration", "C", "Main stays at the accepted starting revision. Mandatory local and mutation evidence is open."),
    ("Publication readiness", "C", "Publisher workflows remained disabled. The new package family has no approved publication path."),
    ("Repository preservation", "A", "Verified exact GitHub candidate, predecessor refs, import parents and eight original tags. One clean canonical checkout."),
]
t = ["# Canonical integration owner review", "", "Canonical integration and publication are withheld.", "",
     f"Production candidate `{candidate}`. Main `{main}`. [Candidate]({candidate_url}) · [Hosted run]({run['url']})", "",
     "| Area | Disposition | Basis |", "| --- | --- | --- |"]
t.extend(f"| {area} | **{value}** | {basis} |" for area, value, basis in dispositions)
t.extend(["", "## Terminal questions", "", "| # | Finding |", "| --- | --- |"])
answers = [
    "Both registration and dependency-servicing implementations were admitted as ancestor candidates.",
    "Both original histories and predecessor evidence were verified and preserved.",
    "Hosted registration evidence was reconciled, including all 18 registration cases. The mandatory local Windows leg remains unexecuted.",
    "The hosted dependency servicing evidence was reconciled. The required local Windows leg remains unexecuted.",
    "Verified the previously remediated dependency pin and audit in the exact final two-platform graphs." if audited else "The Phase B restore proved the remediation. Final comprehensive audit verification remains incomplete.",
    "Production retains Workflow.Abstractions 1.0.0, Baize and Baize.Tools 0.3.0-preview.5, and Nuwa 1.0.0 for their existing contracts. The historical signed Zhinu dependency stays in predecessor and independent downstream lanes.",
    "Workflow.Abstractions 1.0.0 was adopted and its binary/API compatibility checked for both frameworks.",
    "The actual qualified mutation package was unavailable. The observed cached preview does not match admitted provenance.",
    "The relevant pinned test-quality and evidence policy was adopted. Native tool adoption remains open.",
    "Upstream qualified Stryker.NET 4.2.0 on Windows, StrykerJS 10.1.1 on Windows and Ubuntu, and cargo-mutants 25.0.0 on both. Mamag native mutation ran on neither platform.",
    "Genuine Mamag baseline and successor mutation results are NOT EXECUTED.",
    "Historical retry configurations would no longer match renamed exception metadata. The correction recognizes both names. A hosted Linux test found two writers could claim creation of the same immutable directory definition. The correction publishes the completed file with an atomic no-replace link. Both failures retain their behavioral witnesses. Unix write compatibility now requires hard links.",
    "No survivor classification is available without a genuine native mutation population.",
    "Zhinu is the Mamag.Runtime package and project family. Its old durable and telemetry identifiers remain intentionally present.",
    "Fuwen is the Mamag.Language package and project family. Its workflow language and IR contracts remain stable identifiers.",
    "Version 0.1.0-preview.1 comprises Mamag.Runtime, .Sqlite, .Hosting, .Hosting.AspNetCore, .OpenTelemetry, .Testing, .Agents and Mamag.Language, .Compiler, .Runtime, .Inference.Baize. See the fully qualified names in the package mapping.",
    "Active projects, assembly roots and namespaces use Mamag. Public source types still include historical name fragments recorded in the residual register.",
    "Retained historical source records, external ecosystem package IDs, .fuwen and IR contracts, telemetry strings, persisted CLR identities and fingerprint domains.",
    "A genuine predecessor SQLite database was reopened and recovered in the four verified fixture cells." if durable_qualified else "Native recovery was observed in the initial fixture before the compiled lane failed. Complete final migration coverage remains open.",
    "The fixture resumed the native parked run and predecessor admitted compiled plan." if durable_qualified else "Complete predecessor workflow and plan resumption remains unqualified on this candidate.",
    "The fixture preserved the stored CLR input identity, step ID, canonical plan bytes and execution fingerprint." if durable_qualified else "The initial fixture reached and verified canonical bytes and pins before compiled execution failed. See the terminal MIGRATION cell.",
    "NuGet package names, CLR assembly names and namespace roots change. Source consumers must update imports and rebuild. Hosted DI registration and the CLI executable use Mamag names.",
    "Cold backup recovery, explicit rejection and rollback are qualified for the representative fixture, independent of host-specific type migrations." if durable_qualified else "Recovery and rollback procedures do not yet have fully passing evidence.",
    package_summary + ". " + cross_platform,
    f"The exact source-case reconciliation and isolated consumer receipts are in the matrix. {consumer}",
    "All seven published Pilandok archives and actual upstream version pins were inspected. Both packaged preview runtime type-loading jobs passed." if passing("pilandok-baseline") else "The published archive metadata was inspected, with runtime qualification incomplete.",
    "Update the four historical Fuwen/Zhinu package dependencies, imports and appropriate registration calls, rebuild from source, then verify plan admission, execution, persistence, revision fencing, cancellation and authorization.",
    "Mamag production has no reverse package or source dependency on Pilandok.",
    f"The terminal candidate hosted outcome was {run['conclusion']}. Earlier Windows consumer cancellation and fixture failures remain recorded.",
    "The Windows workstation suite remains NOT EXECUTED after fresh preflight denied the registered heavy run.",
    "Canonical integration is withheld. The candidate is retained by exact SHA for review.",
    "Publication readiness is withheld. Historical publisher workflows remain disabled and publication still requires its own authorization.",
    "Both original histories, all eight tags and their original object, commit and tree identities were independently recovered and verified.",
    "One canonical checkout was used. No new Git worktree or clone was created.",
    "Unrelated repositories were inspected read-only. Work was committed only to Mamag.",
    "Obtain the qualified mutation distribution and complete its gated campaigns, obtain legitimate workstation admission or an explicit owner disposition on the local gate, and resolve release and reproducibility scope before authorizing integration.",
    "Continue the bounded qualification closure for those open gates and retain this candidate. Follow with the existing publisher cutover only after integration is accepted. Qualify Pilandok source after the new Mamag family is available.",
    "This evidence package carries a SHA-256 manifest. The exact remotely preserved evidence commit and tree independently bind it to the retained candidate.",
]
t.extend(f"| {index} | {answer} |" for index, answer in enumerate(answers, 1))
t.extend(["", "## Findings and review boundary", "",
          "R-04 remains the open canonical Zhinu release-verifier obligation. F-05b remains an open and separate production cancellation issue. Q-05 remains an open concurrency risk under the previously accepted preview scope. The supplemental historical WSL .NET 8 apphost failure remains recorded.", "",
          "Windows .NET 8 isolated grouped-repeat execution cancelled once at the existing 30-second test cap while SQLite was opening a connection. A preceding full package-consumer run passed. The two runs had the same production and test source for that test. The cancellation did not establish its causal mechanism or close F-05b. No timing allowance changed.", "",
          "The admission, qualification and executed-command ledger are linked in the deliverable index. Keep the predecessor registration, servicing and evidence branches until their shared retention and ownership have been reviewed. The canonical checkout remains on the review candidate. No retained material was retired.", ""])
(root / "terminal-report.md").write_bytes("\n".join(t).encode("utf-8"))
