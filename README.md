# Mamag

Mamag is a durable workflow platform for .NET. It combines embedded workflow execution with typed workflow compilation, immutable plans, persistence and recovery.

## Runtime and language

- `Mamag.Runtime` owns registration, execution, leases, replay and authorization. Add `Mamag.Runtime.Sqlite` for embedded persistence or `Mamag.Runtime.Hosting` to run a worker in the .NET Generic Host.
- `Mamag.Language` and `Mamag.Language.Compiler` own portable workflow definitions, compilation and semantic admission. Use `Mamag.Language.Runtime` to run an admitted definition through the durable runtime.
- `Mamag.Language.Inference.Baize` binds the language inference ports to Baize. Hosts continue to own their trusted catalogues, authorization policies and provider configuration.
- `Mamag.Runtime.Hosting.AspNetCore`, `Mamag.Runtime.OpenTelemetry`, `Mamag.Runtime.Agents` and `Mamag.Runtime.Testing` provide optional integration and conformance support.

The proposed preview package family uses .NET 8 and .NET 10 according to each package's target matrix. Qualified package artifacts can be installed from the authorized candidate feed. Publishing those artifacts is a separate release decision.

## Develop and qualify

Build the unified `Mamag.slnx` on the supported SDKs. To work on one subsystem, use `Mamag.Runtime.slnx` or `Mamag.Language.slnx`. The SQLite example creates a durable run and prints progress while it executes.

```powershell
dotnet build Mamag.slnx -c Release
dotnet run --project samples/Mamag.Runtime.Sample -c Release -f net10.0
```

The repository qualification command builds and tests the source, packs the candidate family, and exercises isolated consumers. Use workstation admission for local runs or the read-only hosted workflow.

```powershell
./eng/Invoke-MamagQualification.ps1 -ResultsDirectory ./artifacts/qualification
```

## Move from the historical packages

Replace the previous packages and CLR namespaces with their corresponding Mamag identities and rebuild the consumer. Existing binary dependencies on the old assemblies keep their original deployment closure. The `.fuwen` extension, canonical IR versions and admitted durable identifiers remain compatibility contracts. Review state and recovery requirements before changing a deployed worker. [Product and migration documentation](docs/mamag/README.md)
