#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('All', 'Build', 'Consumer')]
    [string] $Stage = 'All',

    [string] $ResultsDirectory,

    [ValidatePattern('^0\.0\.0-ci\.[a-z0-9.-]+$')]
    [string] $FuwenPackageVersion = '0.0.0-ci.local',

    [string] $FuwenArtifactsDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$fuwen = Join-Path $repository 'components/fuwen'
if (-not $ResultsDirectory) {
    $ResultsDirectory = Join-Path $repository "artifacts/qualification-$([DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffffff'))"
}
$results = [IO.Path]::GetFullPath($ResultsDirectory)
if ($FuwenArtifactsDirectory) {
    $FuwenArtifactsDirectory = [IO.Path]::GetFullPath($FuwenArtifactsDirectory)
}

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($args -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Get-ZhinuRestoreGraph {
    [xml] $solution = Get-Content -Raw -LiteralPath 'Penghou.Zhinu.slnx'
    $graph = [ordered]@{}
    foreach ($project in $solution.SelectNodes('//Project')) {
        $path = Split-Path -Parent $project.GetAttribute('Path')
        $assets = Get-Content -Raw -LiteralPath "$path/obj/project.assets.json" | ConvertFrom-Json -AsHashtable
        $graph[$path] = [ordered]@{
            Targets = $assets.targets
            Libraries = $assets.libraries
        }
    }
    return $graph
}

$build = Join-Path $results 'build'
$consumer = Join-Path $results 'consumer'
$zhinuArchives = Join-Path $build 'zhinu-packages'
$fuwenArchives = Join-Path $build 'fuwen-packages'

Push-Location $repository
try {
    if ($Stage -ne 'Consumer') {
        New-Item -ItemType Directory -Path $build | Out-Null
        Invoke-DotNet --info | Set-Content -LiteralPath "$build/dotnet-info.txt" -Encoding utf8

        # Preserve the standalone restore resolution and prove that the aggregate
        # restore feeds the same assets to the single Zhinu source test run.
        Invoke-DotNet restore Penghou.Zhinu.slnx
        $standalone = Get-ZhinuRestoreGraph
        $standalone | ConvertTo-Json -Depth 50 | Set-Content -LiteralPath "$build/zhinu-standalone-assets.json" -Encoding utf8

        & "$PSScriptRoot/Test-Mamag.ps1" -ResultsDirectory "$build/source"
        $aggregate = Get-ZhinuRestoreGraph
        $aggregate | ConvertTo-Json -Depth 50 | Set-Content -LiteralPath "$build/zhinu-aggregate-assets.json" -Encoding utf8
        foreach ($project in $standalone.Keys) {
            $before = $standalone[$project] | ConvertTo-Json -Depth 50 -Compress
            $after = $aggregate[$project] | ConvertTo-Json -Depth 50 -Compress
            if ($before -cne $after) { throw "Standalone and aggregate restore differ for $project." }
        }

        $commit = (& git rev-parse HEAD | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}$') { throw 'Cannot identify qualification commit.' }
        if ($env:GITHUB_ACTIONS -eq 'true' -and $commit -cne $env:GITHUB_SHA) { throw 'Checkout and workflow commit differ.' }

        Invoke-DotNet pack Penghou.Zhinu.slnx -c Release --no-build --no-restore -o $zhinuArchives "-p:RepositoryCommit=$commit"
        [xml] $properties = Get-Content -Raw -LiteralPath 'Directory.Build.props'
        $zhinuVersion = [string] $properties.Project.PropertyGroup.Version
        & "$PSScriptRoot/Verify-WorkflowPackageClosure.ps1" -ArtifactsDirectory $zhinuArchives -PackageVersion $zhinuVersion -OutputDirectory "$build/zhinu-qualification"
        & "$PSScriptRoot/Verify-LegacyWorkflowConsumer.ps1" -ArtifactsDirectory $zhinuArchives -PackageVersion $zhinuVersion -OutputDirectory "$build/zhinu-qualification"

        & python "$fuwen/tests/golden/canonical_json_v1.py"
        if ($LASTEXITCODE -ne 0) { throw 'Independent canonical JSON check failed.' }
        & "$fuwen/eng/Test-PublicZhinuBaselineRejection.ps1" |
            Set-Content -LiteralPath "$build/public-zhinu-rejection.json" -Encoding utf8
        Invoke-DotNet pack components/fuwen/Penghou.Fuwen.slnx -c Release --no-build --no-restore -o $fuwenArchives "-p:PackageVersion=$FuwenPackageVersion"
    }

    if ($Stage -ne 'Build') {
        if (-not $FuwenArtifactsDirectory) { $FuwenArtifactsDirectory = $fuwenArchives }
        $feed = Join-Path $consumer 'artifacts/fuwen-candidate'
        New-Item -ItemType Directory -Path $consumer | Out-Null
        New-Item -ItemType Directory -Path $feed, "$consumer/eng" -Force | Out-Null

        # The unchanged source mapping resolves relative to the copied config.
        $config = Join-Path $consumer 'eng/NuGet.Consumer.config'
        Copy-Item -LiteralPath "$fuwen/eng/NuGet.Consumer.config" -Destination $config
        $archives = @(Get-ChildItem -LiteralPath $FuwenArtifactsDirectory -File |
            Where-Object Extension -In '.nupkg', '.snupkg')
        if (@($archives | Where-Object Extension -EQ '.nupkg').Count -ne 4 -or
            @($archives | Where-Object Extension -EQ '.snupkg').Count -ne 4) {
            throw 'The Fuwen candidate must contain four package and four symbol archives.'
        }
        foreach ($archive in $archives) {
            Copy-Item -LiteralPath $archive.FullName -Destination $feed
        }
        $public = Join-Path $consumer 'public-zhinu'
        $receiptPath = Join-Path $consumer 'zhinu-public-baseline.json'
        & "$fuwen/eng/Verify-PublicZhinuBaseline.ps1" -OutputDirectory $public -ReceiptPath $receiptPath
        $baseline = Get-Content -Raw -LiteralPath $receiptPath | ConvertFrom-Json

        $testResults = Join-Path $consumer 'test-results'
        $projects = @('Penghou.Fuwen.MarangConsumer.Tests', 'Penghou.Fuwen.ReviewConsumer.Tests')
        foreach ($framework in @('net8.0', 'net10.0')) {
            foreach ($project in $projects) {
                $projectPath = "$fuwen/tests/$project/$project.csproj"
                $version = "-p:FuwenPackageVersion=$FuwenPackageVersion"
                Invoke-DotNet restore $projectPath --configfile $config --packages "$consumer/cache-$framework" "-p:TargetFramework=$framework" $version
                Invoke-DotNet build $projectPath -c Release -f $framework --no-restore $version
                Invoke-DotNet test $projectPath -c Release -f $framework --no-build --no-restore $version --logger 'trx;LogFilePrefix=consumer' --results-directory $testResults
            }
        }

        & "$fuwen/eng/Verify-PublicCandidateConsumers.ps1" -ArtifactsDirectory $feed -PackageVersion $FuwenPackageVersion -ResultsDirectory $testResults -OutputPath "$consumer/consumer-qualification.json"
        & "$fuwen/eng/Verify-LegacyFuwenConsumer.ps1" -ArtifactsDirectory $feed -PackageVersion $FuwenPackageVersion -ZhinuArtifactsDirectory $public -ZhinuPackageVersion $baseline.Version -OutputDirectory "$consumer/legacy-fuwen"
        foreach ($project in $projects) {
            Invoke-DotNet format "$fuwen/tests/$project/$project.csproj" --verify-no-changes --no-restore
        }
    }
}
finally {
    Pop-Location
}
