# Compiled workflow registration boundary

MAMAG-COMPILED-REGISTRATION-01 starts from `89fc69e35c7d9f8c5335ebba0ad268da7773260b`, tree `43b87359f91c4ed30c036030ec9a7efc50610038`. The predecessor seal `bb23d810de294533438b2d452fdebe4b47cf4e2f610a0bda6ed1b4e9f3b6b39c` covers 639 files. The admitted hosted matrix covered 3,809 source and 32 isolated consumer cases per platform. [Predecessor qualification](https://github.com/jenolaszlo-sketch/mamag/actions/runs/46926736888)

## Lifecycle ownership

| Stage | Owner | Identity or state checked |
| --- | --- | --- |
| Authoring and compilation | Zhinu's native declarative compiler or Fuwen's compiler | Each compiler owns its syntax, type checks, execution graph and canonical form. Fuwen owns the portable IR and group lowering. |
| Semantic admission | Fuwen, using host policy and trusted catalogue | The in-process receipt binds the admitted executable fingerprint, catalogue snapshot and resolved descriptor set. A fresh host obtains a receipt by repeating admission. |
| Catalogue and provider configuration | Host, verified by the receiving adapter | Native registration matches descriptors, type IDs and authorization declarations against the host catalogue. The Fuwen adapter checks provider runtime identity against the receipt and applies the supported profile and provider bounds. |
| Definition storage | Fuwen adapter and immutable definition store | The adapter reloads and compares the executable fingerprint and canonical bytes. Grouped registration separately verifies the admitted hierarchy bundle and reloads the same bytes from the grouped store. |
| Registration | Zhinu | Native declarative registration validates an owned copy of the exact graph used by its adapter. `WorkflowRegistry` atomically reserves a name and version for either adapter or a code-first registration. The Fuwen adapter continues supplying the existing typed registration and immutable native group manifest. |
| Durable start | Zhinu | Stores the registered name, version, input and output contracts, executable fingerprint when defined, separate hierarchy manifest identity and authority binding. |
| Activation and resume | Zhinu | Checks persisted identity against the registration in the durable execution path. A typed registration with an established non-null pin also checks the instance returned by its factory before calling `RunAsync`. An ordinary code-first registration can use an absent fingerprint. |
| Provider invocation and recovery | Zhinu runtime, Fuwen interpreter and host providers | Existing authorization, approvals, evidence, execution fences and native step/group identities govern invocation and reuse. Fresh-process re-admission and registration must reproduce the original pins. |

The compiled executable fingerprint, provider descriptor identity, Fuwen bundle fingerprint and Zhinu group manifest identity protect different contracts. They remain independently verified. Fuwen now reuses the native manifest it translated and validated before storage after the grouped companion passes exact read-back verification.

## Decision

| Alternative | Result |
| --- | --- |
| ALT-0, retain existing mechanics | A caller-owned step list or dependency list can change after successful registration. The adapter can then execute a graph whose fingerprint represents the earlier graph. A typed registration can also cache the fingerprint from one factory result and activate a later result that carries a different or absent fingerprint. |
| ALT-1, add a public compiled registration contract | Adds a versioned API and a new dependency obligation for the Fuwen published-package lane, which builds against an existing signed Zhinu package. The existing typed registration can enforce the activation check. |
| ALT-2, consolidate internally | Selected. Native registration snapshots the step graph once and uses that copy for descriptor checks, graph validation, hashing and execution. Zhinu verifies the already-pinned fingerprint on the actual typed workflow instance before execution. The Fuwen adapter supplies its verified immutable definition and reuses the validated native hierarchy manifest. |

This changes when two inconsistent inputs are rejected by the supported entry points. The existing public types, package graph, serialization, group key rules, migration contracts and provider interfaces are retained. The guard relies on a host factory and its `IWorkflowFingerprint` implementation to describe the instance truthfully. Hosts implementing `IWorkflowRegistration` directly remain responsible for their implementation of that contract. During admission, callers must supply readable collections. Once copied and validated, caller mutations cannot change the executable.

## Qualification traceability

| Invariant | Tests and observations |
| --- | --- |
| R1, exact identity | `CompiledRegistrationBoundaryTests` verifies both mutable collection boundaries, the original durable fingerprint, result, steps and edge, and the two factory mismatches with zero provider calls. `FuwenZhinuWorkflowFactoryTests` checks receipt, registry and immutable store fingerprint agreement. |
| R2, admission integrity | Rejected canonical content leaves no registration, run or provider effect. Fuwen receipt rejection and pre-cancelled admission leave the immutable store empty. Fuwen's `WorkflowDefinitionStoreTests` and `WorkflowGroupDefinitionTests` verify canonical bytes and pins. |
| R3, replay | `DeclarativeVerticalTests.DefinitionIdentity_MatchingFingerprint_Resumes` and `DefinitionIdentity_MismatchedFingerprint_RejectsExecution` exercise independent registries. `FuwenZhinuRecoveryTests` covers unchanged run identity, provider effect reuse and changed definitions. The isolated legacy consumers exercise existing binaries and schema. |
| R4, provider identity | Native contract mismatch leaves no registration, run or provider calls. Fuwen's two runtime identity mismatches reject before storing the definition. |
| R5, hierarchy | Group registration qualification checks the changed execution and changed manifest independently and inspects the parked hierarchy. The grouped process probe, fan-out and selection suites exercise structural membership, keys and epochs. |
| R6, code-first | The code-first activation test leaves a pre-cancelled run pending with no pin, steps or calls, then completes with one call. The registry race admits one registration and only its provider is invoked. |
| R7, public compatibility | Canonical source and signed-package lanes, strict API comparison, package metadata and dependency/restore graphs, precompiled consumers and actual assembly-load provenance. |
| R8, durable authority | `DeclarativeAuthorizationTests`, grouped approval and authority tests, Fuwen recovery and cancellation, and native lease and fencing tests exercise the unchanged enforcement path. Activation rejection preserves the original fingerprint and persists a failure without steps or provider calls. |

R-04, F-05b, Q-05, the supplemental WSL failures and the recorded visibility limits retain their established status. The candidate branch is for exact-commit qualification and owner review. Both NuGet publishers remain disabled.
