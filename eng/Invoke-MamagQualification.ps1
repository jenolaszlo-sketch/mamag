#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('All', 'Build', 'Consumer')][string] $Stage = 'All',
    [string] $ResultsDirectory,
    [string] $PackageArtifactsDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
if (!$ResultsDirectory) { $ResultsDirectory = Join-Path $repository 'artifacts/mamag' }
$results = [IO.Path]::GetFullPath($ResultsDirectory)
$build = Join-Path $results 'build'
$consumer = Join-Path $results 'consumer'
$archives = if ($PackageArtifactsDirectory) { [IO.Path]::GetFullPath($PackageArtifactsDirectory) } else { Join-Path $build 'packages' }
[xml] $props = Get-Content -Raw -LiteralPath "$repository/Directory.Build.props"
$version = [string] $props.Project.PropertyGroup.Version

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE) { throw "dotnet $($args -join ' ') failed ($LASTEXITCODE)." }
}

function Get-TestEnvironment([string] $directory) {
    $loadDirectory = Join-Path $directory 'assembly-loads'
    $hookRoot = Join-Path $directory 'assembly-hook'
    New-Item -ItemType Directory -Path $loadDirectory -Force | Out-Null
    Invoke-DotNet build eng/qualification/AssemblyEvidence.csproj -c Release --artifacts-path $hookRoot | Out-Host
    $hook = @(Get-ChildItem -LiteralPath "$hookRoot/bin" -File -Recurse -Filter 'AssemblyEvidence.dll')
    if ($hook.Count -ne 1) { throw 'Expected one assembly-evidence hook.' }
    '--environment', "DOTNET_STARTUP_HOOKS=$($hook[0].FullName)", '--environment', "MAMAG_ASSEMBLY_EVIDENCE_DIRECTORY=$loadDirectory"
}

function Copy-SourceAssets([string] $directory) {
    [xml] $solution = Get-Content -Raw -LiteralPath 'Mamag.slnx'
    New-Item -ItemType Directory -Path $directory | Out-Null
    foreach ($project in $solution.SelectNodes('//Project')) {
        $relative = $project.GetAttribute('Path')
        $name = [IO.Path]::GetFileNameWithoutExtension($relative)
        $projectDirectory = Split-Path -Parent $relative
        Copy-Item -LiteralPath "$projectDirectory/obj/project.assets.json" -Destination "$directory/$name.json"
    }
}

Push-Location -LiteralPath $repository
try {
    if ($Stage -ne 'Consumer') {
        New-Item -ItemType Directory -Path $build | Out-Null
        Invoke-DotNet --info | Set-Content -LiteralPath "$build/dotnet-info.txt"
        python -B -m unittest discover -s eng/qualification -p test_product_identity.py
        if ($LASTEXITCODE) { throw 'Identity controls failed.' }
        python eng/verify-product-identity.py
        if ($LASTEXITCODE) { throw 'Identity validation failed.' }
        Invoke-DotNet restore Mamag.slnx
        Copy-SourceAssets "$build/source-assets"
        Invoke-DotNet build Mamag.slnx -c Release --no-restore
        Invoke-DotNet format Mamag.slnx --verify-no-changes --no-restore
        $testOptions = Get-TestEnvironment $build
        $testFailures = [Collections.Generic.List[string]]::new()
        foreach ($suite in 'Runtime', 'Language') {
            $options = if ($suite -eq 'Language') { $testOptions } else { @() }
            try {
                Invoke-DotNet test "Mamag.$suite.slnx" -c Release --no-build --no-restore --logger trx `
                    --blame-hang-timeout 5m --blame-hang-dump-type none --results-directory "$build/source/$suite" @options
            } catch {
                $testFailures.Add($_.Exception.Message)
            }
        }
        if ($testFailures.Count) { throw ($testFailures -join [Environment]::NewLine) }
        & "$PSScriptRoot/Verify-AssemblyEvidence.ps1" -Mode Source -EvidenceDirectory "$build/assembly-loads" `
            -OutputPath "$build/source-assembly-proof.json"

        python tests/golden/canonical_json_v1.py
        if ($LASTEXITCODE) { throw 'Independent language canonical JSON check failed.' }
        $commit = git rev-parse HEAD
        if ($LASTEXITCODE -or $commit -notmatch '^[0-9a-f]{40}$') { throw 'Could not identify source revision.' }
        if ($env:GITHUB_ACTIONS -eq 'true' -and $env:GITHUB_SHA -cne $commit) { throw 'Workflow checkout differs.' }
        $products = Get-Content -Raw -LiteralPath 'eng/release-package-contract.json' | ConvertFrom-Json -AsHashtable
        $qualified = [ordered]@{}
        foreach ($id in $products.Keys | Sort-Object) {
            foreach ($target in 'net8.0', 'net10.0') {
                foreach ($extension in 'dll', 'pdb') {
                    $path = "src/$id/bin/Release/$target/$id.$extension"
                    $qualified["$id/lib/$target/$id.$extension"] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
                }
            }
        }
        [ordered]@{ schemaVersion = 1; commit = $commit; run = [long]$env:GITHUB_RUN_ID;
            attempt = [int]$env:GITHUB_RUN_ATTEMPT; files = $qualified } |
            ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$build/qualified-assemblies.json"
        $rawPack = Join-Path $build 'raw-packages'
        Invoke-DotNet pack Mamag.slnx -c Release --no-build --no-restore -o $rawPack "-p:RepositoryCommit=$commit"
        python -B eng/normalize-package-zip.py $rawPack $archives
        if ($LASTEXITCODE) { throw 'Unsigned package ZIP normalization failed.' }
        python -B -m unittest discover -s eng/qualification -p test_product_identity.py
        if ($LASTEXITCODE) { throw 'Identity controls failed.' }
        python eng/verify-product-identity.py --packages $archives --commit $commit --receipt "$build/package-identity.json"
        if ($LASTEXITCODE) { throw 'Package identity and provenance validation failed.' }
        & "$PSScriptRoot/Verify-PackageSourceLink.ps1" -PackageDirectory $archives -Commit $commit `
            -OutputPath "$build/package-sourcelink.json"
        $repack = Join-Path $build 'repack'
        $rawRepack = Join-Path $build 'raw-repack'
        Invoke-DotNet pack Mamag.slnx -c Release --no-build --no-restore -o $rawRepack "-p:RepositoryCommit=$commit"
        python -B eng/verify-package-reproducibility.py $rawPack $rawRepack "$build/raw-package-reproducibility.json"
        if ($LASTEXITCODE) { throw 'Raw package payloads failed repeated packing verification.' }
        python -B eng/normalize-package-zip.py $rawRepack $repack
        if ($LASTEXITCODE) { throw 'Repeat package ZIP normalization failed.' }
        python -B eng/verify-package-reproducibility.py $archives $repack "$build/package-reproducibility.json" --require-archive-equality
        if ($LASTEXITCODE) { throw 'Normalized package archive bytes failed repeated packing verification.' }
        & "$PSScriptRoot/Verify-WorkflowPackageClosure.ps1" -ArtifactsDirectory $archives -PackageVersion $version `
            -OutputDirectory "$build/runtime-package-qualification"
    }

    if ($Stage -ne 'Build') {
        $null = New-Item -ItemType Directory -Path $consumer
        $config = Join-Path $consumer 'NuGet.Config'
        $escaped = [Security.SecurityElement]::Escape($archives)
        @"
<configuration>
  <packageSources><clear /><add key="candidate" value="$escaped" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
  <packageSourceMapping><packageSource key="candidate"><package pattern="Mamag.*" /></packageSource><packageSource key="nuget.org"><package pattern="*" /></packageSource></packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $config
        $testOptions = Get-TestEnvironment $consumer
        foreach ($suite in 'Marang', 'Review') {
            $name = "Mamag.Language.${suite}Consumer.Tests"
            $project = "tests/$name/$name.csproj"
            $cache = Join-Path $consumer 'package-cache'
            Invoke-DotNet restore $project --configfile $config --packages $cache "-p:MamagPackageVersion=$version"
            $path = "tests/$name/obj/project.assets.json"
            $assets = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json -AsHashtable
            foreach ($target in 'net8.0', 'net10.0') {
                $mamag = $assets.targets[$target].GetEnumerator() | Where-Object Key -Like 'Mamag.*/*'
                if (!$mamag -or ($mamag | Where-Object { $_.Value.type -ne 'package' -or ($_.Key -split '/')[1] -ne $version })) {
                    throw "$name resolved an unexpected candidate reference on $target."
                }
            }
            if ($assets.libraries.Keys -match '^Penghou\.(Zhinu|Fuwen)') { throw "$name resolved a historical product package." }
            Copy-Item -LiteralPath $path -Destination "$consumer/$name-assets.json"
            Invoke-DotNet build $project -c Release --no-restore
            Invoke-DotNet format $project --verify-no-changes --no-restore
            Invoke-DotNet test $project -c Release --no-build --no-restore --logger trx `
                --blame-hang-timeout 5m --blame-hang-dump-type none --results-directory "$consumer/test-results/$suite" @testOptions
        }
        & "$PSScriptRoot/Verify-AssemblyEvidence.ps1" -Mode Consumer -EvidenceDirectory "$consumer/assembly-loads" `
            -OutputPath "$consumer/consumer-assembly-proof.json" -PackageDirectories $archives
    }
}
finally { Pop-Location }
