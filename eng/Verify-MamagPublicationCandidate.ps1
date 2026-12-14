#Requires -Version 7.0
param([Parameter(Mandatory)][long] $RunId, [Parameter(Mandatory)][string] $ArtifactsDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = 'jenolaszlo-sketch/mamag'
$root = Split-Path $PSScriptRoot -Parent
$commit = git -C $root rev-parse HEAD
if ($LASTEXITCODE -or $commit -cne $env:GITHUB_SHA -or $env:GITHUB_REF -cne 'refs/heads/main') {
    throw 'Publisher preparation requires the exact canonical main checkout.'
}
function Invoke-GhJson {
    $result = & gh api @args
    if ($LASTEXITCODE) { throw "GitHub qualification lookup failed ($LASTEXITCODE)." }
    $result | ConvertFrom-Json
}
$main = Invoke-GhJson "repos/$repo/git/ref/heads/main"
if ($main.object.sha -cne $commit) { throw 'Remote main changed after checkout.' }
$run = Invoke-GhJson "repos/$repo/actions/runs/$RunId"
if ($run.head_sha -cne $commit -or $run.head_branch -cne 'main' -or $run.head_repository.full_name -cne $repo -or
    $run.path -cne '.github/workflows/ci.yml' -or $run.status -cne 'completed' -or $run.conclusion -cne 'success' -or
    $run.event -notin 'push', 'workflow_dispatch') { throw 'The requested CI run did not successfully qualify this main commit.' }
$runs = Invoke-GhJson "repos/$repo/actions/workflows/ci.yml/runs?branch=main&head_sha=$commit&per_page=50"
$latest = $runs.workflow_runs | Where-Object { $_.event -in 'push', 'workflow_dispatch' } | Select-Object -First 1
if (!$latest -or $latest.id -ne $RunId) { throw 'A newer canonical CI run exists. Earlier qualification cannot substitute.' }
$jobs = Invoke-GhJson "repos/$repo/actions/runs/$RunId/attempts/$($run.run_attempt)/jobs?per_page=100"
foreach ($required in 'build', 'consumer-proof', 'durable-migration', 'pilandok-baseline') {
    foreach ($platform in 'windows-latest', 'ubuntu-latest') {
        $matches = @($jobs.jobs | Where-Object name -CEQ "$required ($platform)")
        if ($matches.Count -ne 1 -or $matches[0].conclusion -cne 'success') { throw "Mandatory hosted job differs: $required ($platform)." }
    }
}
$releaseJob = @($jobs.jobs | Where-Object name -CEQ 'release-candidate')
if ($releaseJob.Count -ne 1 -or $releaseJob[0].conclusion -cne 'success') { throw 'Canonical release candidate verification did not pass.' }
$artifacts = Invoke-GhJson "repos/$repo/actions/runs/$RunId/artifacts?per_page=100"
$artifact = @($artifacts.artifacts | Where-Object name -CEQ 'mamag-verified-release-candidate')
if ($artifact.Count -ne 1 -or $artifact[0].expired -or $artifact[0].workflow_run.id -ne $RunId -or
    $artifact[0].workflow_run.head_sha -cne $commit -or $artifact[0].digest -notmatch '^sha256:[0-9a-f]{64}$') {
    throw 'Expected one verifiable release candidate artifact from the exact source run.'
}
if (Test-Path -LiteralPath $ArtifactsDirectory) { throw 'Artifact destination already exists.' }
New-Item -ItemType Directory -Path $ArtifactsDirectory | Out-Null
$archive = Join-Path $ArtifactsDirectory 'candidate.zip'
Invoke-WebRequest -Headers @{ Authorization = "Bearer $env:GH_TOKEN"; Accept = 'application/vnd.github+json' } `
    -Uri "https://api.github.com/repos/$repo/actions/artifacts/$($artifact[0].id)/zip" -OutFile $archive
if ("sha256:$((Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant())" -cne $artifact[0].digest) {
    throw 'Downloaded workflow archive differs from the GitHub artifact digest.'
}
$unpacked = Join-Path $ArtifactsDirectory 'verified'
Expand-Archive -LiteralPath $archive -DestinationPath $unpacked
python -B "$PSScriptRoot/verify-mamag-release.py" --packages $unpacked --manifest "$unpacked/release-candidate.json" `
    --qualified-assemblies "$unpacked/qualified-assemblies.json" `
    --commit $commit --run $RunId --attempt $run.run_attempt
if ($LASTEXITCODE) { throw 'Canonical release verification refused the candidate.' }
& "$PSScriptRoot/Verify-PackageSourceLink.ps1" -PackageDirectory $unpacked -Commit $commit `
    -OutputPath (Join-Path $ArtifactsDirectory 'verified-sourcelink.json')
$manifest = Get-Content -Raw -LiteralPath "$unpacked/release-candidate.json" | ConvertFrom-Json -AsHashtable
& "$PSScriptRoot/Verify-PackageAssemblyIdentity.ps1" -ArchiveDirectory $unpacked -PackageVersion $manifest.version `
    -OutputPath (Join-Path $ArtifactsDirectory 'verified-assembly-identities.json')
foreach ($product in $manifest.packages.Keys) {
    $id = $product.ToLowerInvariant()
    $version = $manifest.version.ToLowerInvariant()
    $public = Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/$id/$version/$id.$version.nupkg" `
        -Method Head -SkipHttpErrorCheck
    if ($public.StatusCode -ne 404) { throw "Public package absence was not established for $product $version ($($public.StatusCode))." }
}
@{ commit = $commit; run = $RunId; attempt = $run.run_attempt; artifact = $artifact[0].id; digest = $artifact[0].digest } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $ArtifactsDirectory 'publisher-preparation.json')
