# Dependency audit and servicing decision

## D-DS04 Authoritative advisory reconciliation

Microsoft's two high-severity advisories CVE-2026-128145 and CVE-2026-136570 cover `System.Text.Json` in the .NET 10 package line from `10.0.0` through `10.0.15` inclusive. Both list `10.0.16` as patched. The official NuGet package index had no newer stable patch in that line during the review. The fresh package dependency metadata for .NET 8 requires `System.IO.Pipelines 10.0.16` and `System.Text.Encodings.Web 10.0.16` as lower bounds. [CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) · [CVE-2026-136570](https://github.com/advisories/GHSA-mr7c-36pq-2g89) · [Microsoft .NET 10.0.16 release](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.16/10.0.16.md) · [Official NuGet metadata](https://www.nuget.org/packages/System.Text.Json/10.0.16)

The monitored failure is a restore audit finding in Mamag's dependency closure. No vulnerability exploitation was part of this commission. The pre-servicing control runs cover two exact source identities on two hosts. `NU1903` was reported for four projects and both advisory IDs in each cell. The affected package originates in two sets of external packages.

| Affected project | Target | Origin of the previous JSON package version |
| --- | --- | --- |
| `Penghou.Zhinu.Agents` | .NET 8 | Microsoft Agents AI Workflows 1.17.0 and its AI and Extensions.AI dependency graph |
| `Penghou.Zhinu.Agents.Tests` | .NET 8 | Project reference to Agents, inheriting the same graph |
| `Penghou.Zhinu.Hosting.Tests` | .NET 8 | Microsoft.Extensions.Hosting 10.0.9 and its Configuration.Json, Logging.Console and Logging.EventSource dependencies |
| `Penghou.Zhinu.Sample` | .NET 8 | Microsoft.Extensions.Hosting 10.0.9 and the same three Extensions paths |

The .NET 10 target graphs did not contain the affected standalone JSON package version. Fuwen's source-reference and signed public package lanes use different Zhinu reference kinds and are independently compared. They have no dependency on the Agents or full Extensions.Hosting roots from this finding. The reconstructed baseline identifies package resolution. Its existing runtime observation tooling did not record `System.Text.Json` for these profiles, and historical vulnerable load events remain **NOT EXECUTED**. The serviced observation measures those profiles without preloading the observed package into the hook.

## D-DS06 Servicing alternatives

| Option | Assessment |
| --- | --- |
| Update all introducing external packages | Widens the delta across Microsoft Agent Framework and Extensions.Hosting and depends on every upstream graph releasing a coordinated patch. |
| Lift the JSON minimum globally | Adds the requirement to independent components and .NET 10 framework targets. The repository has no central package-management mechanism for this override. |
| Add a framework-specific floor at the three introducing roots | Selected. The .NET 8 package resolves at least `10.0.16` using standard NuGet direct dependency resolution. The Agents test project inherits the Agents reference. .NET 10 keeps its framework resolution. |

The published dependency declaration change is an added `.NET 8` `System.Text.Json` minimum of `10.0.16` in the `Penghou.Zhinu.Agents` package. This protects future consumers of that serviced package's agent path and still permits newer compatible versions. The corresponding change in the sample and Hosting.Tests affects only repository build and validation profiles. The three XML additions are independently reviewable after the admitted registration commit. Auditing, severity, warnings as errors, configured feeds, test inclusion, package identity and publisher controls are preserved. [NuGet PackageReference and target-specific dependencies](https://learn.microsoft.com/nuget/consume-packages/package-references-in-project-files) · [NuGet dependency resolution](https://learn.microsoft.com/en-us/nuget/concepts/dependency-resolution)
