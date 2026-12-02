# Mamag qualification

Use PowerShell 7 and the .NET 10 SDK for build and format. Install the .NET 8 and .NET 10 SDKs for full qualification, including platform apphost packs and test runtimes, and put Python 3 on PATH for the independent JSON vector. Hosted qualification runs on Windows and Ubuntu without cached build outputs.

| Task | Command from the repository root |
| --- | --- |
| Build, format and test both components | `pwsh -File eng/Test-Mamag.ps1` |
| Build, format and test one component | `pwsh -File eng/Test-Mamag.ps1 -Component Zhinu` or `-Component Fuwen` |
| Qualify both package families and isolated consumers | `pwsh -File eng/Invoke-MamagQualification.ps1` |

The source command verifies Fuwen's canonical Zhinu project references whenever Fuwen is included. Full qualification compares the standalone and aggregate Zhinu restore graphs, records actual test and probe assembly loads, and packs and checks Zhinu including its precompiled legacy consumer. The Fuwen package stage restores the exact signed public Zhinu dependency with separate build outputs and a fresh cache, then packs Fuwen with a CI-only version. Use the full or Build-stage command to pack Fuwen and preserve its exact dependency range. The Fuwen consumer stage restores Marang and Review fixtures from the exact candidate and public dependency feeds, tests both frameworks, and checks archives and precompiled binary and schema compatibility. It uses separate caches for each framework. The hosted consumer jobs independently consume the Ubuntu producer archives on both operating systems.

Full qualification writes dated results under `artifacts/` by default. Use `-ResultsDirectory` for a fresh location with sufficient disk space. Keep independent runs against the same checkout sequential because they share project build directories. The full command also accepts `-Stage Build` or `-Stage Consumer` for CI and diagnosis. To repeat a consumer run, pass a fresh results directory and the original `-FuwenArtifactsDirectory` and `-FuwenPackageVersion`. Retain the original failed receipt.

The root `ci.yml` workflow is the required hosted lane. It preserves the Zhinu release qualification producer artifact and measures workflow success across both build and both consumer jobs. All jobs use read permissions. Package upload steps retain CI evidence. The two NuGet publisher workflows remain disabled pending separate owner authorization.

Component solutions, fault probes and release rehearsal scripts remain available for focused cases. The matrix follows project targets. The ASP.NET package contains .NET 8 and .NET 10 assemblies, and its endpoint regression project executes on .NET 10. WSL package qualification remains supplemental. [Release controls](releasing.md)
