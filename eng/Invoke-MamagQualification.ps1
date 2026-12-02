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

function New-AssemblyTestEnvironment([string] $StageDirectory) {
    $hookOutput = Join-Path $StageDirectory 'assembly-hook'
    $evidenceDirectory = Join-Path $StageDirectory 'assembly-loads'
    New-Item -ItemType Directory -Path $evidenceDirectory | Out-Null
    Invoke-DotNet build eng/qualification/AssemblyEvidence.csproj -c Release --artifacts-path $hookOutput | Out-Host
    $hook = @(Get-ChildItem -LiteralPath "$hookOutput/bin" -Filter 'AssemblyEvidence.dll' -Recurse -File)
    if ($hook.Count -ne 1) { throw 'Expected a single assembly evidence hook.' }
    $hookPath = $hook[0].FullName
    if ($env:DOTNET_STARTUP_HOOKS) {
        $hookPath = "$env:DOTNET_STARTUP_HOOKS$([IO.Path]::PathSeparator)$hookPath"
    }
    return "DOTNET_STARTUP_HOOKS=$hookPath", "MAMAG_ASSEMBLY_EVIDENCE_DIRECTORY=$evidenceDirectory"
}

function Build-FuwenPackageLane {
    $public = Join-Path $build 'public-zhinu'
    $receiptPath = Join-Path $build 'zhinu-public-baseline.json'
    & "$fuwen/eng/Verify-PublicZhinuBaseline.ps1" -OutputDirectory $public -ReceiptPath $receiptPath
    $baseline = Get-Content -Raw -LiteralPath $receiptPath | ConvertFrom-Json
    $buildOutputs = Join-Path $build 'fuwen-package-build'
    $packageCache = Join-Path $build 'fuwen-package-cache'
    $solution = 'components/fuwen/Penghou.Fuwen.slnx'
    $properties = @("-p:ArtifactsPath=$buildOutputs", "-p:RestorePackagesPath=$packageCache", '-p:MamagUsePublishedZhinu=true')
    Invoke-DotNet restore $solution --configfile components/fuwen/NuGet.config @properties
    $assetResults = Join-Path $build 'package-assets'
    New-Item -ItemType Directory -Path $assetResults | Out-Null
    foreach ($project in 'Penghou.Fuwen.Zhinu', 'Penghou.Fuwen.GroupProcessProbe', 'Penghou.Fuwen.Zhinu.Tests') {
        $assetPath = "$buildOutputs/obj/$project/project.assets.json"
        $assets = Get-Content -Raw -LiteralPath $assetPath | ConvertFrom-Json
        $libraries = @($assets.libraries.PSObject.Properties | Where-Object Name -Like 'Penghou.Zhinu*')
        if ("Penghou.Zhinu/$($baseline.Version)" -notin $libraries.Name) {
            throw "$project did not resolve the public Zhinu baseline."
        }
        foreach ($library in $libraries) {
            $id, $version = $library.Name -split '/', 2
            $package = $baseline.Packages | Where-Object Id -EQ $id
            if ($library.Value.type -ne 'package' -or $version -ne $baseline.Version -or -not $package) {
                throw "$project resolved unexpected Zhinu dependency $($library.Name)."
            }
            $archive = Join-Path $packageCache "$($library.Value.path)/$($package.Nupkg.ToLowerInvariant())"
            if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $package.NupkgSha256) {
                throw "$project resolved an archive that differs from the signed public baseline for $($library.Name)."
            }
        }
        Copy-Item -LiteralPath $assetPath -Destination "$assetResults/$project.json"
    }
    Invoke-DotNet build $solution -c Release --no-restore @properties
    Invoke-DotNet pack $solution -c Release --no-build --no-restore -o $fuwenArchives @properties "-p:PackageVersion=$FuwenPackageVersion"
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

        $loadEnvironment = New-AssemblyTestEnvironment $build
        & "$PSScriptRoot/Test-Mamag.ps1" -ResultsDirectory "$build/source" -FuwenTestEnvironment $loadEnvironment
        & "$PSScriptRoot/Verify-AssemblyEvidence.ps1" -Mode Source -EvidenceDirectory "$build/assembly-loads" -OutputPath "$build/source-assembly-proof.json"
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
        Build-FuwenPackageLane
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

        $loadEnvironment = New-AssemblyTestEnvironment $consumer
        $testOptions = foreach ($variable in $loadEnvironment) { '--environment'; $variable }
        $testResults = Join-Path $consumer 'test-results'
        $projects = @('Penghou.Fuwen.MarangConsumer.Tests', 'Penghou.Fuwen.ReviewConsumer.Tests')
        foreach ($framework in @('net8.0', 'net10.0')) {
            foreach ($project in $projects) {
                $projectPath = "$fuwen/tests/$project/$project.csproj"
                $version = "-p:FuwenPackageVersion=$FuwenPackageVersion"
                Invoke-DotNet restore $projectPath --configfile $config --packages "$consumer/cache-$framework" "-p:TargetFramework=$framework" $version
                Invoke-DotNet build $projectPath -c Release -f $framework --no-restore $version
                Invoke-DotNet test $projectPath -c Release -f $framework --no-build --no-restore $version --logger 'trx;LogFilePrefix=consumer' --results-directory $testResults @testOptions
            }
        }

        & "$PSScriptRoot/Verify-AssemblyEvidence.ps1" -Mode Consumer -EvidenceDirectory "$consumer/assembly-loads" -OutputPath "$consumer/consumer-assembly-proof.json" -PackageDirectories $feed, $public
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
