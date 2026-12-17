# PILANDOK-MAMAG-ADOPTION-01 handoff

Pilandok remains a separate repository. Its currently qualified published `0.1.0-preview.7` package set is associated with source `716ddd39e71df4becacf9ae7ccb0198a917fdac0`. The independent Mamag hosted package-only fixture restores that published family from NuGet and verifies its historical dependency closure on Windows and Linux with .NET 8 and .NET 10. Existing consumers retain that closure for the published preview. [Pilandok package identity](https://www.nuget.org/packages/Pilandok.Planning.Durable/0.1.0-preview.7)

| Pilandok package | Changes needed for Mamag |
| --- | --- |
| `Pilandok.Planning` | Replace `Penghou.Fuwen` with `Mamag.Language`. Rebuild source for the renamed CLR assembly, namespace and model references. Preserve the plan envelope and exact admitted IR contracts. |
| `Pilandok.Planning.AI` | Replace `Penghou.Fuwen.Compiler` with `Mamag.Language.Compiler`. Update compiler namespace references. Keep the provider abstractions and reconcile the independent Baize, Baize Router and Baize Tools dependencies before changing their versions. |
| `Pilandok.Planning.Durable` | Replace `Penghou.Fuwen`, `Penghou.Fuwen.Compiler`, `Penghou.Fuwen.Zhinu` and `Penghou.Zhinu` with `Mamag.Language`, `.Compiler`, `.Runtime` and `Mamag.Runtime` respectively. Update corresponding code imports and applicable DI `AddMamag` calls. Rebuild durable adapters against the proposed preview package set. |
| `Pilandok.Execution`, `.Abstractions`, `.Authorization`, `.Codex` | No direct Mamag migration indicated by the admitted preview nuspecs. Rebuild the complete downstream package family in the adoption commission and verify indirect edges before any release. |

Prove admission and denial decisions, revision fencing with a concurrent/stale actor, cancellation propagation, immutable plan replay, retry, durable identity and SQLite recovery from genuine historical data. Retain the cold backup and require incompatible-plan and rollback witnesses. Verify hosted and embedded runtime paths, provider integration, and package-only consumers on both operating systems and supported frameworks. Previously shipped Pilandok binaries reference the original upstream assemblies. The new family requires source migration and recompilation.
