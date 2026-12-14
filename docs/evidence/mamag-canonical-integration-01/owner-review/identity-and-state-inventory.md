# Product identity and durable contracts

## Proposed active package families

| Historical package | Canonical package, project, assembly and namespace root | Responsibility |
| --- | --- | --- |
| `Penghou.Zhinu` | `Mamag.Runtime` | Native durable workflow execution, registration and authorization |
| `Penghou.Zhinu.Sqlite` | `Mamag.Runtime.Sqlite` | Persistence and recovery |
| `Penghou.Zhinu.Hosting` | `Mamag.Runtime.Hosting` | Worker and dependency-injection integration |
| `Penghou.Zhinu.Hosting.AspNetCore` | `Mamag.Runtime.Hosting.AspNetCore` | ASP.NET Core lifecycle endpoints |
| `Penghou.Zhinu.OpenTelemetry` | `Mamag.Runtime.OpenTelemetry` | Provider-independent telemetry integration |
| `Penghou.Zhinu.Testing` | `Mamag.Runtime.Testing` | Store and runtime test support |
| `Penghou.Zhinu.Agents` | `Mamag.Runtime.Agents` | Microsoft Agent Framework integration |
| `Penghou.Fuwen` | `Mamag.Language` | Portable language model, immutable definitions and canonical form |
| `Penghou.Fuwen.Compiler` | `Mamag.Language.Compiler` | Typed compilation and semantic admission |
| `Penghou.Fuwen.Zhinu` | `Mamag.Language.Runtime` | Admission-bound adapter to Mamag's durable runtime |
| `Penghou.Fuwen.Baize` | `Mamag.Language.Inference.Baize` | Concrete Baize and Nuwa integration |

The provider suffix reflects the adapter's public bindings, types and direct dependency on Baize and Nuwa. Provider-neutral inference ports already belong to the language runtime. The proposed family starts at `0.1.0-preview.1` under new public names. The official NuGet index returned 404 for all eleven proposed IDs at inspection time. [Package availability](proposed-package-availability.json)

The active target structure is root `src`, `tests`, `samples`, `docs` and `eng`, with the consolidated solution authoritative. Tests, process probes and consumer projects should retain their project role and framework restrictions. Published predecessor binaries and sealed records keep their historical names and exact identities. Existing Pilandok package binaries refer to their original upstream assemblies. Adoption of the new names requires recompilation of downstream source.

## Durable identity inventory

| Surface | Retention and qualification requirement |
| --- | --- |
| Run and step input/output types | Runtime type IDs contain the full CLR name and simple assembly name. Generic full names also embed nested argument assembly-qualified names. Preserve old owned type IDs at the point of observation, including generic, array and nested use, while leaving host-owned types unchanged. Validate independently through recovered predecessor rows. |
| Native compiled activity descriptors | Activity contract IDs encode named CLR types, user or owned assembly identity and recursive array and generic type structure. These IDs participate in canonical graph fingerprints. Preserve historical named-type IDs and compare compiler and recovery fingerprints for genuine predecessor candidates. |
| Workflow names, versions and run IDs | These are host or persisted identities. Rename branding in metadata without rewriting workflow keys or registration values. |
| Durable step identities and effects | Persisted root and child operation keys, checkpoint requests, delay markers, retry and compensation state must resolve to the original values and must not repeat committed provider effects. |
| Hierarchical manifests and selection epochs | Original byte domains under `penghou.zhinu.activity-*` govern canonical manifest, occurrence, fan-out and closure fingerprints. Keep their exact bytes. |
| SQLite rows and schema | Preserve existing schema version, tables, columns, enum values, serialization and stable operation IDs. Qualify against actual predecessor database bytes, with in-flight resume and readable rejection behavior. |
| Language files and intermediate representation | Preserve `.fuwen`, `fuwen-ir/v*`, compiler and canonical JSON contract versions, workflow language syntax and recorded semantic identity. These are interoperability contracts, including for Pilandok. |
| Canonical plan and companion bytes | Keep exact canonical case, field names and digest domains. Continue verifying receipt, immutable stored definition, provider binding and hierarchy with their original pins. |
| Error records and telemetry | Error type names can be written to persisted diagnostic payloads. Treat durable representations separately from displayed text. Existing listener names or contract tags need explicit compatibility decisions and a residual register. |
| CLI | Deliberate executable branding can change. Keep applicable arguments, exit-code behavior, structured output fields and schema of consumable output. |
| Public source and binary identity | New packages, assemblies and namespaces are an explicit binary break. Preserve durable state semantics independently and document the source migration and historic binary compatibility lanes. |

Approval to change a public name does not authorize mutation of any persisted record. Existing release, audit and hosted gates remain evidence requirements throughout the transition.
