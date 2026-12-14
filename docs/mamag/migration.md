# Migrating from Zhinu and Fuwen to Mamag

Mamag preview changes NuGet package names, CLR assembly names and most product namespace roots. Rebuild consumers from source. Retain the former packages for applications that still load the former assemblies by name. No type-forwarding or in-place binary replacement is provided by this preview.

## Runtime and language consumers

| Former namespace or package | Mamag replacement |
| --- | --- |
| `Penghou.Zhinu` | `Mamag.Runtime` |
| `Penghou.Zhinu.Sqlite` | `Mamag.Runtime.Sqlite` |
| `Penghou.Zhinu.Hosting` | `Mamag.Runtime.Hosting` |
| `Penghou.Zhinu.Hosting.AspNetCore` | `Mamag.Runtime.Hosting.AspNetCore` |
| `Penghou.Zhinu.OpenTelemetry` | `Mamag.Runtime.OpenTelemetry` |
| `Penghou.Zhinu.Testing` | `Mamag.Runtime.Testing` |
| `Penghou.Zhinu.Agents` | `Mamag.Runtime.Agents` |
| `Penghou.Fuwen` | `Mamag.Language` |
| `Penghou.Fuwen.Compiler` | `Mamag.Language.Compiler` |
| `Penghou.Fuwen.Zhinu` | `Mamag.Language.Runtime` |
| `Penghou.Fuwen.Baize` | `Mamag.Language.Inference.Baize` |

Keep the family on matching preview versions. Change dependency registration call sites from `AddZhinu*` to the corresponding `AddMamag*` methods. Use the `mamag` executable for CLI entry points. Existing `.fuwen` file extensions and `fuwen-ir/v*` contracts remain valid identifiers. The historical telemetry source and meter strings remain in use so existing subscriptions and dashboards can continue to match emitted data.

## Durable databases and admitted plans

Before changing binaries, quiesce workers and providers. Take a consistent SQLite backup using SQLite backup facilities, or use a cold copy after all connections close and the WAL has been checkpointed. Retain the immutable definition store, workflow name and version registrations, dependencies and binaries used to seed the database. Test on a copy with equivalent registration and provider configuration. Load persisted plan bytes through the definition integrity boundary and perform normal catalogue and capability admission before re-registering. A changed execution fingerprint requires the existing explicit migration or restart path.

For `DirectoryWorkflowDefinitionStore`, use a private, host-owned writable directory. On Unix its filesystem must support atomic same-directory hard links. Filesystems without that capability fail the write explicitly. An interrupted writer can leave a unique staging file. Atomic publication prevents partial reads during a competing write. Power-loss durability is outside the directory store contract. Back up the published definitions with the database when you need both to recover together.

Use the retained predecessor database, plan store and binaries when rolling back. Data written after cutover and externally visible provider effects need their own reconciliation. Restoring a database backup cannot undo external calls. Host-owned assembly or type renames need a host migration. The owned identity mapping covers the listed Mamag assemblies and does not infer a third-party alias.

## Pilandok downstream

The seven released Pilandok `0.1.0-preview.7` archives belong to source revision `716ddd39e71df4becacf9ae7ccb0198a917fdac0`. Planning references `Penghou.Fuwen 0.1.0-preview.11`. Planning.AI references `Penghou.Fuwen.Compiler 0.1.0-preview.11` and independently references the Baize family. Planning.Durable references `Penghou.Fuwen`, `Penghou.Fuwen.Compiler`, `Penghou.Fuwen.Zhinu` at `0.1.0-preview.11` and `Penghou.Zhinu 0.1.0-preview.14`. Keep the old dependency closure with released Pilandok. A Pilandok source migration should update these project references and namespace imports, rebuild all seven packages together and test planning validation, immutable admission, compiled replay, supervision, revision fencing, cancellation and authorization on Windows and Linux with .NET 8 and 10. Baize and Hufu remain independent dependencies subject to Pilandok's own qualification. Releasing rebuilt Pilandok packages requires its own owner approval.

The Mamag durable recovery fixture checks renamed runtime/language packages with an admitted predecessor. Its scope is the fixture's database and plan. Pilandok's published package-loading fixture covers its existing dependency graph. A full Pilandok source revision migration depends on a later downstream qualification against a released Mamag package family.
