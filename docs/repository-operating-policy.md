# Repository operating policy

GitHub is the authoritative source of repository state. Use `main` as the default branch and for routine development. Keep one persistent local working copy, commit coherent changes, and push regularly. Existing CI, qualification, and release controls govern changes to `main`.

Use the registered canonical checkout for work on Mamag. Git worktree creation is prohibited, as is creating another clone for isolation. When a temporary branch is required, use it sequentially in the canonical checkout and record its purpose and review boundary. Preserve branches and evidence until the owner authorizes their retirement.

Preserve independent qualification, signed-package provenance, release authorization, and original evidence seals. Store authoritative historical evidence remotely with exact identities, verification receipts, and recovery instructions. Treat disposable local build and execution outputs as replaceable once the authoritative results are retrievable.

The restricted recovery evidence repository indexes accepted baselines, owner decisions, outstanding findings, and archives. Repository access is required to retrieve its records. [Recovery evidence index](https://github.com/jenolaszlo-sketch/penghou-recovery-evidence/blob/main/evidence-index.md)
