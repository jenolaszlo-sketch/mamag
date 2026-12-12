# Qualification matrix

The admitted baseline comprises 3,809 source cases and 32 isolated package-consumer cases per platform. The 1,950 affected-project cases below are a subset of the admitted source cases. The supplemental test run covers the two modified projects and keeps the normal NuGet audit policies in effect. [Admitted hosted run](https://github.com/jenolaszlo-sketch/mamag/actions/runs/46926736888) · [Supplemental run](https://github.com/jenolaszlo-sketch/mamag/actions/runs/49018716153)

| Qualification cell | Ubuntu .NET 8 | Ubuntu .NET 10 | Windows .NET 8 | Windows .NET 10 |
| --- | ---: | ---: | ---: | ---: |
| Zhinu SQLite affected-project suite | 757 passed | 757 passed | 757 passed | 757 passed |
| Fuwen Zhinu bridge affected-project source suite | 227 passed | 227 passed | 227 passed | 227 passed |
| Prior affected-project cases by identity | 975 matched | 975 matched | 975 matched | 975 matched |
| Added boundary cases | 9 passed | 9 passed | 9 passed | 9 passed |
| Affected library source restore and package hash comparison | 3 matched | 3 matched | 3 matched | 3 matched |

| Required gate | Status |
| --- | --- |
| Canonical hosted Windows and Ubuntu standalone and aggregate qualification | Both standalone restores failed with `NU1903` in the same four .NET 8 projects. The gate blocked the integrated run across .NET 8 and .NET 10. The exact predecessor control reproduced the diagnostics. |
| Full source cases | Canonical source tests were not reached. The supplemental source run independently validated 1,950 of the 3,809 prior identities per platform, plus 18 additions. The remaining 1,859 prior identities per platform are outstanding for this candidate. |
| Signed public-package lane and candidate package metadata | Candidate producer and signed-public dependency lane were blocked before packaging. The original signed public packages, exact package pins and predecessor provenance remain recoverable. |
| 32 isolated package consumer cases per platform | Both dependent consumer jobs were skipped before .NET 8 and .NET 10 execution. |
| Legacy binaries and schemas | Existing SQLite and Fuwen source recovery and schema cases in the supplemental suites passed. The standalone precompiled and isolated legacy package jobs were not reached. |
| Strict public API comparison | 20 source-binary comparisons passed with strict API and parameter-name rules. Twelve compare the affected hosted Zhinu, Zhinu.Sqlite and Fuwen.Zhinu assemblies against the predecessor outputs. Eight compare Zhinu and Zhinu.Sqlite against the verified signed-public library bytes. This covers both TFMs and hosted OS builds. [API results](api-compat.json) |
| Full restore graph and runtime load provenance | Twelve affected-source restore cells matched. Canonical full aggregate restore comparison and actual isolated managed and native assembly-load provenance were not reached. The supplemental assemblies have exact-commit build and artifact provenance. |
| Local Windows .NET 8 and .NET 10 | Registered, denied at three workstation checkpoints, then reconciled. Full local compilation, test, pack and consumer cells unexecuted. |
| Supplemental WSL | Existing apphost and package failures remain recorded at their admitted scope. |
| Git provenance and publisher controls | Candidate tree, both histories, eight tags and disabled NuGet publishers verified. |

The additional cases cover two mutable collection shapes, two kinds of compiled artifact or catalogue rejection, concurrent duplicates, two activated-factory mismatches, cancelled code-first activation with durable resume, and cancelled Fuwen admission. Each was executed on both supported frameworks and both hosted platforms. Existing Fuwen provider-runtime and receipt negatives also gained explicit empty-store assertions. [R1–R8 design traceability](https://github.com/jenolaszlo-sketch/mamag/blob/f52fd027ec9a3aa9ca475fe4440e72cb1ccae33e/docs/compiled-registration-boundary.md) · [Exact case comparison](hosted-diagnostic-test-parity.json) · [Scoped restore comparison](diagnostic-restore-parity.json)
