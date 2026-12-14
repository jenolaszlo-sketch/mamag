#Requires -Version 7.0
param([Parameter(Mandatory)][string] $CandidateFile, [Parameter(Mandatory)][string] $OutputFile,
      [Parameter(Mandatory)][string] $Checkout)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = 'jenolaszlo-sketch/mamag'
$root = (Resolve-Path -LiteralPath $Checkout).Path.Replace('\', '/')
$candidate = Get-Content -Raw -LiteralPath $CandidateFile | ConvertFrom-Json
$baseline = Get-Content -Raw -LiteralPath "$PSScriptRoot/recoverability.json" | ConvertFrom-Json

function Invoke-Git {
    $result = & git -C $root @args
    if ($LASTEXITCODE) { throw "Git command failed: $args" }
    $result
}

function Invoke-GhJson {
    $result = & gh api @args
    if ($LASTEXITCODE) { throw "GitHub API command failed: $args" }
    $result | ConvertFrom-Json
}

function Get-Refs($remote, $patterns) {
    $refs = @{}
    foreach ($line in @(Invoke-Git ls-remote --exit-code $remote @patterns)) {
        $sha, $ref = $line -split "`t", 2
        $refs[$ref] = $sha
    }
    $refs
}

$expectedBranches = [ordered]@{
    main = $baseline.remote_refs.main
    'codex/mamag-source-reference-01' = $baseline.remote_refs.source_reference
    'codex/mamag-compiled-registration-01' = $baseline.remote_refs.registration
    'codex/mamag-compiled-registration-evidence-01' = $baseline.remote_refs.registration_evidence
    'codex/mamag-dependency-servicing-01' = $baseline.remote_refs.candidate
    'codex/mamag-dependency-servicing-evidence-01' = '42b2d23cc84e687151bba36fa8bfbb5c239f6c23'
}
$expectedBranches[$candidate.branch] = $candidate.commit
$patterns = @($expectedBranches.Keys | ForEach-Object { "refs/heads/$_" }) + 'refs/tags/*'
$origin = Get-Refs origin $patterns
$historical = Get-Refs 'https://github.com/jenolaszlo-sketch/penghou-fuwen.git' @('refs/tags/*')
foreach ($branch in $expectedBranches.Keys) {
    if ($origin["refs/heads/$branch"] -cne $expectedBranches[$branch]) { throw "Unexpected remote ref: $branch" }
}
if ((Invoke-Git rev-parse --path-format=absolute --git-common-dir) -cne "$root/.git" -or
    (Invoke-Git rev-parse refs/heads/main) -cne $baseline.remote_refs.main -or
    (Invoke-Git remote get-url origin) -cne "https://github.com/$repo.git" -or
    (Invoke-Git branch --show-current) -cne $candidate.branch -or
    (Invoke-Git rev-parse HEAD) -cne $candidate.commit) { throw 'Unexpected local identity, branch, or tip.' }
$worktrees = @(Invoke-Git worktree list --porcelain | Where-Object { $_ -like 'worktree *' })
if ($worktrees.Count -ne 1 -or $worktrees[0] -cne "worktree $root") { throw 'Canonical checkout count changed.' }
$localChanges = @(Invoke-Git --no-optional-locks status --porcelain=v1)
if ($localChanges.Count) { throw 'Uncommitted canonical work remains.' }

$metadata = Invoke-GhJson "repos/$repo" --jq '{id,full_name,default_branch}'
if ($metadata.id -ne $baseline.repository.id -or $metadata.default_branch -cne 'main') { throw 'Remote repository identity differs.' }
$remoteTip = Invoke-GhJson "repos/$repo/git/commits/$($candidate.commit)" --jq '{sha,tree:.tree.sha,parents:[.parents[].sha]}'
if ($remoteTip.sha -cne $candidate.commit -or $remoteTip.tree -cne $candidate.tree) { throw 'Remote candidate object differs.' }
$merge = Invoke-GhJson "repos/$repo/git/commits/$($baseline.original_merge.sha)" --jq '{sha,tree:.tree.sha,parents:[.parents[].sha]}'
if ($merge.tree -cne $baseline.original_merge.tree.sha -or
    ($merge.parents -join ',') -cne ($baseline.original_merge.parents.sha -join ',')) { throw 'Original history import differs.' }
foreach ($ancestor in @($merge.parents) + $merge.sha + $baseline.remote_refs.candidate) {
    Invoke-Git merge-base --is-ancestor $ancestor $candidate.commit
}
$tags = foreach ($tag in $baseline.original_tags) {
    $refs = if ($tag.repository -ceq $repo) { $origin } else { $historical }
    $commit = $refs["$($tag.ref)^{}"] ?? $refs[$tag.ref]
    if ($refs[$tag.ref] -cne $tag.object -or $commit -cne $tag.commit) { throw "Retained tag differs: $($tag.ref)" }
    $tree = Invoke-GhJson "repos/$($tag.repository)/git/commits/$commit" --jq '.tree.sha | @json'
    if ($tree -cne $tag.tree) { throw "Original tagged tree differs: $($tag.ref)" }
    $tag
}
if (@($tags).Count -ne 8) { throw 'Expected to recover eight original tags.' }

$published = @(Invoke-Git diff --name-only $baseline.remote_refs.main $candidate.commit -- .github/workflows | Where-Object { $_ -cne '.github/workflows/ci.yml' })
if ($published.Count) { throw 'Publisher workflow files changed.' }
$ci = (Invoke-Git show "$($candidate.commit):.github/workflows/ci.yml") -join "`n"
if ($ci -notmatch '(?m)^  contents: read$' -or $ci -match '(?im):\s*write\s*$|\bnuget push\b') { throw 'Unexpected CI write permission or publishing command.' }
$workflows = @(Invoke-GhJson "repos/$repo/actions/workflows" --jq '[.workflows[]|select(.id==335565479 or .id==335565480 or .id==432943190)|{id,path,state}]')
if (@($workflows | Where-Object state -CEQ 'disabled_manually').Count -ne 2 -or
    ($workflows | Where-Object id -EQ 335565479).state -cne 'active') { throw 'CI or publisher control differs.' }

[ordered]@{
    checked = [DateTimeOffset]::Now.ToString('o')
    repository = $metadata
    branch = $candidate.branch
    local_main = $baseline.remote_refs.main
    local_head = $candidate.commit
    local_status = $localChanges
    local_checkout_count = $worktrees.Count
    remote_branches = $expectedBranches
    remote_candidate = $remoteTip
    original_import = $merge
    original_tags = @($tags)
    ci_is_read_only = $true
    workflows = $workflows
} | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $OutputFile
