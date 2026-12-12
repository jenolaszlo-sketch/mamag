#Requires -Version 7.0
param([Parameter(Mandatory)][string] $SourceRoot,
      [Parameter(Mandatory)][string] $ExpectedCommit,
      [Parameter(Mandatory)][string] $ResultsDirectory)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE) { throw "dotnet $($args -join ' ') failed ($LASTEXITCODE)." }
}

$null = New-Item -ItemType Directory -Path $ResultsDirectory
Invoke-DotNet build "$PSScriptRoot/DependencyLoadEvidence.csproj" -c Release -o "$ResultsDirectory/hook"
$hook = "$ResultsDirectory/hook/DependencyLoadEvidence.dll"
$projects = [ordered]@{
    'agents-tests' = 'tests/Penghou.Zhinu.Agents.Tests/Penghou.Zhinu.Agents.Tests.csproj'
    'hosting-tests' = 'tests/Penghou.Zhinu.Hosting.Tests/Penghou.Zhinu.Hosting.Tests.csproj'
    'hosting-sample' = 'samples/Penghou.Zhinu.Sample/Penghou.Zhinu.Sample.csproj'
}

Push-Location -LiteralPath $SourceRoot
try {
    $current = git rev-parse HEAD
    if ($LASTEXITCODE -or $current -cne $ExpectedCommit -or (git status --porcelain)) {
        throw 'Dependency observation source identity differs from admission.'
    }
    $current | Set-Content -LiteralPath "$ResultsDirectory/source-commit.txt"
    foreach ($entry in $projects.GetEnumerator()) {
        $profile = $entry.Key
        $project = $entry.Value
        $parent = Split-Path -Parent $project
        Invoke-DotNet build $project -c Release
        $profileRoot = "$ResultsDirectory/$profile"
        $null = New-Item -ItemType Directory -Path $profileRoot
        Copy-Item -LiteralPath "$parent/obj/project.assets.json" -Destination "$profileRoot/project.assets.json"
        $assets = Get-Content -Raw -LiteralPath "$profileRoot/project.assets.json" | ConvertFrom-Json -AsHashtable
        $archives = foreach ($id in 'System.Text.Json', 'System.Text.Encodings.Web', 'System.IO.Pipelines') {
            $target = @($assets.targets['net8.0'].GetEnumerator() | Where-Object Key -Like "$id/*")
            if ($target.Count -ne 1 -or $target[0].Key -ne "$id/10.0.16") { throw "$profile has the wrong $id restore result." }
            $package = $assets.libraries[$target[0].Key]
            $archiveName = "$($id.ToLowerInvariant()).10.0.16.nupkg"
            $root = @($assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $package.path } | Where-Object { Test-Path -LiteralPath "$_/$archiveName" })
            if ($root.Count -ne 1) { throw "Expected a single fresh archive for $id in the hosted restore." }
            $archive = "$($root[0])/$archiveName"
            $metadata = Get-Content -Raw -LiteralPath "$($root[0])/.nupkg.metadata" | ConvertFrom-Json
            $contentHash = $metadata.contentHash
            if ($contentHash -cne $package.sha512) { throw "$id NuGet content hash differs from the restore receipt." }
            if ($metadata.source -ne 'https://api.nuget.org/v3/index.json') { throw "$id was not restored from the approved feed." }
            $binaryHash = (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant()
            $remote = [Net.Http.HttpClient]::new()
            $remote.Timeout = [TimeSpan]::FromSeconds(30)
            try {
                $uri = "https://api.nuget.org/v3-flatcontainer/$($id.ToLowerInvariant())/10.0.16/$archiveName"
                $official = $remote.GetByteArrayAsync($uri).GetAwaiter().GetResult()
                $officialHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($official)).ToLowerInvariant()
                if ($binaryHash -cne $officialHash) { throw "$id archive differs from official feed bytes." }
            }
            finally { $remote.Dispose() }
            $runtime = @($target[0].Value.runtime.Keys | Where-Object { [IO.Path]::GetFileName($_) -eq "$id.dll" })
            if ($runtime.Count -ne 1) { throw "Expected one runtime asset for $id in the .NET 8 graph." }
            $binary = "$($root[0])/$($runtime[0])"
            if (!(Test-Path -LiteralPath $binary)) { throw "Missing .NET 8 package library for $id." }
            [ordered]@{ id=$id; version='10.0.16'; source=$metadata.source; archiveSha256=$binaryHash;
                        nugetContentSha512=$contentHash; officialArchiveSha256=$officialHash;
                        librarySha256=(Get-FileHash -LiteralPath $binary).Hash.ToLowerInvariant() }
        }
        $archives | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$profileRoot/archives.json"

        foreach ($framework in 'net8.0', 'net10.0') {
            $out = "$profileRoot/$framework"
            $null = New-Item -ItemType Directory -Path $out
            if ($profile -eq 'hosting-sample') {
                $env:DOTNET_STARTUP_HOOKS = $hook
                $env:MAMAG_DEPENDENCY_LOAD_RECEIPTS = $out
                try {
                    Invoke-DotNet "$parent/bin/Release/$framework/Penghou.Zhinu.Sample.dll" |
                        Tee-Object -FilePath "$out/sample.log"
                }
                finally {
                    $env:DOTNET_STARTUP_HOOKS = $null
                    $env:MAMAG_DEPENDENCY_LOAD_RECEIPTS = $null
                }
                if (!(Select-String -Quiet -LiteralPath "$out/sample.log" -SimpleMatch 'Result: sample-analyze-plan-implement')) {
                    throw "$profile $framework did not complete its durable sample workflow."
                }
            } else {
                Invoke-DotNet test $project -f $framework -c Release --no-build --no-restore `
                    --logger 'trx;LogFileName=profile.trx' --results-directory $out `
                    --environment "DOTNET_STARTUP_HOOKS=$hook" --environment "MAMAG_DEPENDENCY_LOAD_RECEIPTS=$out"
            }
        }
    }
}
finally { Pop-Location }
