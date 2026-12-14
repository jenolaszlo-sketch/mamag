# Residual Mamag identities

| Seen in | Classification and disposition |
| --- | --- |
| `components/fuwen` and earlier commission documentation and evidence | Historical material. Preserve the original language, references, and Git identities. Use the root Mamag solutions for active development. |
| `Penghou.Workflow.Abstractions`, `Penghou.Baize`, `Penghou.Baize.Tools`, and `Penghou.Nuwa` | External packages. Their exact active versions and reasons are recorded in the dependency decisions. |
| `Penghou.Zhinu` and `Penghou.Fuwen` in predecessor package consumers and migration fixtures | Genuine historical packages and assemblies. Keep these records and aliases so the historical fixtures use the real predecessor closure. |
| `.fuwen`, `fuwen-ir/v*`, `fuwen-language/v1`, canonical JSON, compiler and fingerprint versions | Language and interoperability contracts retained by design. |
| `penghou.zhinu.activity-*` and prior fingerprint and hash domains | Persisted identities. Retain the original bytes so a rename does not generate new IDs for existing operations. |
| `Penghou.Zhinu`, `Penghou.Zhinu.Sqlite`, `zhinu.*`, and language diagnostic identifiers | Existing `ActivitySource`, meter, span, metric, and diagnostic values. Retain these values for compatibility with existing instrumentation and diagnostic consumers. |
| Historical CLR tokens in `ContractTypeIdentity`, persisted error records and tests | Existing durable IDs for owned types. Keep original values when creating or comparing stored records. Host-defined identities require host-specific migration if hosts rename them. |
| Public source symbols such as `ZhinuOptions`, `IZhinuSqliteDatabase`, `ZhinuException`, `FuwenSourceCompiler`, `FuwenContracts`, `FuwenZhinuWorkflowFactory` and related step types | Remaining CLR source names inside the new namespaces. Some participate in persisted type and exception identities. Others remain source branding debt. Package and namespace consolidation alone does not close the public-symbol naming objective. |
| `MarangHostAdapter` example string referring to former source path and solution | Historical fixture payload consumed as data. It does not drive current build or repository navigation. |
| Historical publisher workflows and release-qualification instructions | Recipient identities are intentionally frozen and disabled. A release-tooling migration and owner authorization are required before publication. |
