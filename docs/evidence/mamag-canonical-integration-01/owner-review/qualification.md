# Final qualification matrix

Candidate `1c7fa3851ec19e0ff9e282acdc9eeaf2b4f8df59`. [Hosted run](https://github.com/jenolaszlo-sketch/mamag/actions/runs/49234292383)

| Gate | Recorded result |
| --- | --- |
| Clean restore, release build and formatting | Ubuntu success, Windows success |
| Source regression and exact predecessor population | Ubuntu passed (3833 cases), Windows passed (3833 cases) |
| Isolated Mamag consumers and exact predecessor population | Ubuntu passed (32 cases), Windows passed (32 cases) |
| Candidate package metadata, runtime closure and Source Link | Ubuntu success, Windows success |
| Portable PDB and managed assembly identity | Two-platform package receipts and independent archive inspection. |
| Same-run packaging reproducibility | ubuntu-latest 22/22 logical payloads and 0/22 byte-identical ZIP containers, windows-latest 22/22 logical payloads and 0/22 byte-identical ZIP containers |
| Cross-platform archive comparison | The exact candidate had 0/22 identical logical payloads across the two runner operating systems. |
| Stable dependency, comprehensive audit and .NET 8 remediation | Verified in final hosted source restore graphs and job logs. |
| Durable database, plan, rejection and rollback | Ubuntu success, Windows success. All four OS and framework cells resumed the genuine predecessor database and plan, rejected a different plan and recovered the cold backup with the predecessor binaries. |
| Published Pilandok package closure and type loading | Ubuntu success, Windows success |
| Whole Pilandok source migration | NOT EXECUTED. Separate downstream qualification. |
| Native Penghou baseline, native negative controls, survivor and before/after evidence | NOT EXECUTED. Qualified archive could not be retrieved. |
| Mandatory local Windows servicing suite | NOT EXECUTED. The latest workstation preflight denied projected C: reserve and physical memory for the registered heavy Windows run. |
| Supplemental WSL package qualification | Historical .NET 8 apphost failure remains recorded as MSB3030. |

## Independent checks

Test reconciliation uses raw TRX definitions and outcomes, including the test framework, assembly, class, method, display name and multiplicity. The comparison projects the known old assembly and namespace prefixes to the new names. Two methods that exercise renamed dependency-registration APIs have explicit name mappings. The only expected additional source cases are three new durable identity/exception policy tests on each framework. The reconciliation does not project argument values or observed outcomes.

Public API baseline projection independently compared 4,902 entries across 22 files against the pre-rename candidate. It applies the namespace, assembly-root and `AddMamag` source naming changes while preserving quoted values. It found no unexpected additions or removals after projection. This is a source contract comparison. The renamed assembly identities are a published-consumer binary break and require recompilation.

Package verification reads real `.nupkg` and `.snupkg` archives and their managed metadata. Source Link is checked in the Portable PDB custom debug metadata against the exact GitHub revision. Same-run repacking compares the logical entry payload, including assemblies, XML documentation, README, nuspec and symbols. OPC wrapper metadata and ZIP layout are reported separately. This establishes repeat-pack payload consistency. Independent builds on different operating systems produced different payload bytes. [Portable PDB Source Link specification](https://github.com/dotnet/runtime/blob/main/docs/design/specs/PortablePdb-Metadata.md#source-link-c-and-vb-compilers)

The immutable directory store regression was observed on hosted Linux with two successful creators for one definition. The correction uses an atomic no-replace link of a complete, verified file on Unix. A competing writer validates the stored bytes and reports `AlreadyExists`. The existing test also reads back the exact bytes and verifies temporary files were removed. The persisted paths, fingerprints and payload format are unchanged. Unix store directories now require hard-link support and fail closed on other filesystem errors. Windows uses the existing no-replace move. [Unix file move implementation](https://raw.githubusercontent.com/dotnet/runtime/v8.0.24/src/libraries/System.Private.CoreLib/src/System/IO/FileSystem.Unix.cs)

The successor restore checker records all 54 source target graphs per platform and exact package SHA-512 entries. The public NuGet source and existing all-dependency audit at low or higher severity are required. The Windows runner also reports its installed Visual Studio NuGet and .NET library-pack directories. Package identities and archive fingerprints are compared with the Linux graphs. The checker verifies the three .NET 8 servicing pins for `System.Text.Json 10.0.16` and rejects candidate project graphs with historical Zhinu/Fuwen package edges or a production dependency on Pilandok. Published Pilandok retains its own historical package closure.

Read-only inspection of the four hosted migration fixture cells verified SQLite integrity and schema versions, exact original plan bytes, persisted CLR input identity, step IDs and recorded execution fingerprints. Both recovered runs completed on the successor and the cold predecessor rollback. The incompatible plan left the original fingerprint and a failed run with no new compiled step and no additional provider effect. The retained ZIP contains the independently checked databases and raw process records.

The independently executed proofs do not constitute a separate human review. Review source, compatibility projections, raw tool receipts and this decision record together before accepting integration.
