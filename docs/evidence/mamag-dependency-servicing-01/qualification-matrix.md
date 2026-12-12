# Qualification and integration readiness

## D-DS11 through D-DS17 Canonical execution and traceability

Canonical read-only CI ran at `a56250021ca1d38f2cf48ea6d9bda4e39318abff`. The same recipe built and tested both hosted operating systems and fed both consumers the exact Ubuntu-produced Fuwen packages with the original signed public Zhinu closure. [Canonical run](https://github.com/jenolaszlo-sketch/mamag/actions/runs/49027730726) · [Artifact digests](hosted-artifact-list.json)

| Source or consumer test population | Ubuntu .NET 8 | Ubuntu .NET 10 | Windows .NET 8 | Windows .NET 10 |
| --- | ---: | ---: | ---: | ---: |
| Admitted original source identities | 1,902 | 1,907 | 1,902 | 1,907 |
| Admitted registration cases | 9 | 9 | 9 | 9 |
| Serviced source cases passed | 1,911 | 1,916 | 1,911 | 1,916 |
| Isolated package consumer cases passed | 16 | 16 | 16 | 16 |

The 3,809 original cases are the sum of supported assembly and TFM cells on each host. The 18 registration additions are nine cases per TFM and reproduce their exact predecessor assembly, class, method, parameterized name, outcome and multiplicity. There are 19 source assembly and TFM cells and four isolated consumer cells per host. The servicing commit adds, renames, skips and removes zero cases. [Exact population comparison](hosted-test-parity.json)

| Gate | Exact result |
| --- | --- |
| Combined restore and Release build | Passed on both hosts. Canonical standalone and combined Zhinu restores agreed across all 18 projects. |
| Formatting and full source tests | Passed in the canonical build job on both hosts. This includes Zhinu and Fuwen, the 18 registration cases and all 3,809 previously admitted cases. |
| Audit and compatible restore | All four canonical jobs succeeded. No observed NuGet audit-data, vulnerability, package mismatch, incompatibility or downgrade diagnostics in the declared check. Only four .NET 8 project graphs differ from before-state; all three changed package names are accounted for. |
| Pack and source provenance | Eleven package and symbol pairs verified per host. Versioning and layout match the established baseline. The only intentional dependency metadata change is the Agents .NET 8 minimum. |
| Strict public API | 84 of 84 binary comparisons passed across the hosted OS and TFM outputs. This includes 44 source-reference comparisons, 12 comparisons against the admitted registration binaries and 28 against the verified signed public Zhinu closure. Strict API and parameter-name rules were applied. [Exact binary comparisons](api-compat.json) |
| Signed public dependency and isolated packages | Both signed public baseline verification and bad-hash rejection passed. Source-reference and signed-package Fuwen restore receipts match their corresponding admitted inputs. All 32 isolated consumer cases passed on each host. |
| Legacy binaries and schemas | Both Zhinu package verifiers and both Fuwen legacy consumers passed. Preserved schema-10 baseline rows and run identities. The original signed bridge still rejects unsupported schema 4 and preserves the original bytes. |
| Assembly-load provenance | Both canonical producer and consumer lanes observed the expected managed assemblies and native SQLite. The separate exact-source observation verified 12 actual profiles. .NET 8 loaded the official package bytes of System.Text.Json 10.0.16 and .NET 10 loaded its serviced shared framework on both systems. |
| Local Windows, .NET 8 and .NET 10 | **NOT EXECUTED**. Registered, denied at resource-admission checkpoints and reconciled with no temporary workspace created. |
| Supplemental WSL | **NOT EXECUTED**. The previously accepted supplemental `MSB3030` apphost and package failures remain on record. |

The before-state observation wrapper retained 18 graphs and audit logs per cell despite exiting with the expected restore failure code. The first runtime helper stopped at a package hash receipt comparison. The corrected second run reconciled the NuGet content hash with restore metadata, the archive bytes with the official feed, and actual assembly bytes with the correct package or framework. Only the unfinished runtime cells were repeated. [Before-state observations](https://github.com/jenolaszlo-sketch/mamag/actions/runs/49028339736) · [Runtime evidence](https://github.com/jenolaszlo-sketch/mamag/actions/runs/49028721031) · [Normalized assembly provenance](dependency-load-provenance.json)

## D-DS23 Readiness decisions

| Judgment | Disposition |
| --- | --- |
| Dependency servicing correctness | Established for the exact successor. The admitted audit findings are resolved there with normal checks in effect. |
| Registration consolidation | Full hosted product and consumer qualification passed. Existing ALT-2 behavior and R1–R8 remain within the verified scope. |
| Canonical integration | Withheld for the outstanding local Windows requirement. Both original histories are in the candidate ancestry, and promotion is technically a fast-forward from the exact admitted main. |
| Public package release | Outside this decision. R-04 is open and both publication workflows remain disabled. |
| Mutation harness adoption | Independently **BLOCKED** pending exact preview distribution intake. Readiness investigation and bounded Windows campaign design are complete. |

An owner-authorized promotion would first recheck the expected local and remote `main` SHA, the exact candidate ref, audit and qualification evidence and publisher states. It would then fast-forward canonical main to the exact production commit, push that ref through the normal hooks and verify GitHub by exact identity. The evidence branch and all predecessor branches remain retained. No promotion or publication step was executed.

| Commission gate | Status |
| --- | --- |
| G-DS01 and G-DS02 | Admitted. Exact predecessor refs, seals, test populations, affected graphs and authoritative advisories verified. Historical vulnerable loads **NOT EXECUTED**. |
| G-DS03 and G-DS04 | Passed. The independently reviewable servicing commit resolves the expected .NET 8 package paths and passes the preserved audit. |
| G-DS05 | Passed in the demonstrated hosted scope. Package metadata, API checks, runtime and signed evidence passed. |
| G-DS06 through G-DS08 | Passed. Full hosted source and isolated legacy and consumer gates qualify the accepted registration behavior. |
| G-DS09 | Reconciled. Local Windows and WSL were **NOT EXECUTED**. The local gate remains an open integration qualification. |
| G-DS10 | Passed. The accepted architecture and both component reference lanes are retained. |
| G-DS11 | Readiness assessment complete. Mutation execution is **BLOCKED** pending exact archive intake. |
| G-DS12 | Owner gate reached with Disposition B. Integration withheld. |
