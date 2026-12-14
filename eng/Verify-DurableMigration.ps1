#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PredecessorPackages,
    [Parameter(Mandatory)][string] $CandidatePackages,
    [Parameter(Mandatory)][string] $PackageVersion,
    [Parameter(Mandatory)][string] $ResultsDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $ResultsDirectory | Out-Null
$results = (Resolve-Path -LiteralPath $ResultsDirectory).Path
$predecessor = (Resolve-Path -LiteralPath $PredecessorPackages).Path
$candidate = (Resolve-Path -LiteralPath $CandidatePackages).Path
$admission = Get-Content -Raw -LiteralPath "$PSScriptRoot/durable-predecessor.json" | ConvertFrom-Json -AsHashtable

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE) { throw "dotnet $($args -join ' ') failed ($LASTEXITCODE)." }
}

function New-Consumer($name, $feed, $expected, $predecessorBuild) {
    $directory = Join-Path $results $name
    New-Item -ItemType Directory -Path $directory | Out-Null
    Copy-Item -LiteralPath "$PSScriptRoot/fixtures/RecoveryFixture.cs" -Destination "$directory/Program.cs"
    $references = foreach ($package in $expected.GetEnumerator()) {
        '    <PackageReference Include="{0}" Version="[{1}]" />' -f $package.Key, $package.Value
    }
    $define = if ($predecessorBuild) { '<DefineConstants>PREDECESSOR</DefineConstants>' } else { '' }
    $project = "$directory/Fixture.csproj"
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFrameworks>net8.0;net10.0</TargetFrameworks>
    <Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    $define
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs" />
$($references -join "`n")
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $project
    $map = ($expected.Keys | ForEach-Object { "<package pattern=`"$_`" />" }) -join ''
    $source = [Security.SecurityElement]::Escape($feed)
    $config = "$directory/NuGet.Config"
    @"
<configuration>
  <packageSources><clear /><add key="archive" value="$source" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
  <packageSourceMapping><packageSource key="archive">$map</packageSource><packageSource key="nuget.org"><package pattern="*" /></packageSource></packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $config
    Invoke-DotNet restore $project --configfile $config --packages "$directory/cache" | Out-Host
    $assetsFile = "$directory/obj/project.assets.json"
    $assets = Get-Content -Raw -LiteralPath $assetsFile | ConvertFrom-Json -AsHashtable
    foreach ($tfm in 'net8.0', 'net10.0') {
        $products = @($assets.targets[$tfm].GetEnumerator() | Where-Object Key -Match '^(?:Mamag\.|Penghou\.(?:Zhinu|Fuwen))')
        if ($products.Count -ne $expected.Count) { throw "$name resolved an unexpected product package on $tfm." }
        foreach ($package in $products) {
            $id, $version = $package.Key -split '/', 2
            if ($package.Value.type -cne 'package' -or $expected[$id] -cne $version) {
                throw "$name resolved an unexpected product package: $($package.Key) on $tfm."
            }
        }
    }
    Copy-Item -LiteralPath $assetsFile -Destination "$results/$name-assets.json"
    Invoke-DotNet build $project -c Release --no-restore | Out-Host
    $directory
}

function Invoke-Fixture($binary, $mode, $directory, $log) {
    & dotnet $binary $mode $directory 2>&1 | Tee-Object -FilePath $log | Out-Host
    if ($LASTEXITCODE) { throw "Recovery fixture $mode failed: $log" }
}

$oldProducts = [ordered]@{}
foreach ($package in $admission.packages) {
    $archive = Join-Path $predecessor $package.file
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $package.sha256) {
        throw "Predecessor archive differs from the admitted package: $($package.file)."
    }
    $oldProducts[$package.id] = $package.version
}
$newProducts = [ordered]@{
    'Mamag.Runtime' = $PackageVersion
    'Mamag.Runtime.Sqlite' = $PackageVersion
    'Mamag.Language' = $PackageVersion
    'Mamag.Language.Compiler' = $PackageVersion
    'Mamag.Language.Runtime' = $PackageVersion
}
$oldConsumer = New-Consumer 'predecessor' $predecessor $oldProducts $true
$newConsumer = New-Consumer 'candidate' $candidate $newProducts $false

foreach ($tfm in 'net8.0', 'net10.0') {
    $old = "$oldConsumer/bin/Release/$tfm/Fixture.dll"
    $new = "$newConsumer/bin/Release/$tfm/Fixture.dll"
    $cell = Join-Path $results $tfm
    New-Item -ItemType Directory -Path $cell | Out-Null
    $baseline = Join-Path $cell 'baseline'
    Invoke-Fixture $old seed $baseline "$cell/01-seed.log"
    foreach ($sidecar in 'workflows.db-wal', 'workflows.db-shm') {
        if (Test-Path -LiteralPath "$baseline/$sidecar") { throw "Predecessor database retained $sidecar." }
    }
    $baselineHash = (Get-FileHash -LiteralPath "$baseline/workflows.db" -Algorithm SHA256).Hash
    $files = 'workflows.db', 'plan.json', 'predecessor.json', 'provider-effects.txt', 'retry-policy.json'
    foreach ($copy in 'successor', 'incompatible', 'rollback') {
        $directory = Join-Path $cell $copy
        New-Item -ItemType Directory -Path $directory | Out-Null
        foreach ($file in $files) {
            Copy-Item -LiteralPath "$baseline/$file" -Destination $directory
        }
        if ((Get-FileHash -LiteralPath "$directory/workflows.db" -Algorithm SHA256).Hash -cne $baselineHash) {
            throw 'The cold recovery copy differs from the predecessor.'
        }
    }
    Invoke-Fixture $new resume "$cell/successor" "$cell/02-resume.log"
    Invoke-Fixture $new reject "$cell/incompatible" "$cell/03-reject.log"
    $cellRoot = (Resolve-Path -LiteralPath $cell).Path
    $rollback = Join-Path $cellRoot 'rollback'
    $advanced = Join-Path $cellRoot 'rollback-before-restore'
    Invoke-Fixture $new resume $rollback "$cell/04-before-restore.log"
    $advancedHash = (Get-FileHash -LiteralPath "$rollback/workflows.db" -Algorithm SHA256).Hash
    if ($advancedHash -ceq $baselineHash -or (Test-Path -LiteralPath "$rollback/workflows.db-wal") -or
        (Test-Path -LiteralPath "$rollback/workflows.db-shm") -or
        (Resolve-Path -LiteralPath $rollback).Path -cne $rollback -or (Test-Path -LiteralPath $advanced)) {
        throw 'Rollback trial did not produce cold advanced state in the owned fixture path.'
    }
    Move-Item -LiteralPath $rollback -Destination $advanced
    New-Item -ItemType Directory -Path $rollback | Out-Null
    foreach ($file in $files) { Copy-Item -LiteralPath "$baseline/$file" -Destination $rollback }
    $restoredHash = (Get-FileHash -LiteralPath "$rollback/workflows.db" -Algorithm SHA256).Hash
    if ($restoredHash -cne $baselineHash) { throw 'The verified cold checkpoint was not restored.' }
    Invoke-Fixture $old resume $rollback "$cell/05-rollback.log"
    if ((Get-FileHash -LiteralPath "$baseline/workflows.db" -Algorithm SHA256).Hash -cne $baselineHash) {
        throw 'The retained recovery copy changed.'
    }
    [ordered]@{
        framework = $tfm
        baselineCommit = $admission.commit
        baselineRun = $admission.run
        baselineDatabaseSha256 = $baselineHash
        databaseBeforeRestoreSha256 = $advancedHash
        restoredDatabaseSha256 = $restoredHash
        preservedPlanSha256 = (Get-FileHash -LiteralPath "$baseline/plan.json").Hash
        historicalRetryPolicySha256 = (Get-FileHash -LiteralPath "$baseline/retry-policy.json").Hash
        status = 'passed'
    } | ConvertTo-Json | Set-Content -LiteralPath "$cell/result.json"
}
