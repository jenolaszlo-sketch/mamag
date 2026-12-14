#Requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string] $ResultsDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -cne 'true') { throw 'This campaign requires the qualified hosted Windows engine cell.' }
$root = Split-Path $PSScriptRoot -Parent
$commit = git -C $root rev-parse HEAD
if ($LASTEXITCODE -or $commit -cne $env:GITHUB_SHA) { throw 'Campaign checkout differs from the intended GitHub revision.' }
$results = [IO.Path]::GetFullPath($ResultsDirectory)
$feed = Join-Path $results 'feed'
$tools = Join-Path $results 'tools'
New-Item -ItemType Directory -Path $feed | Out-Null
$env:NUGET_PACKAGES = Join-Path $results 'nuget-cache'
$env:DOTNET_CLI_HOME = Join-Path $results 'dotnet-home'
$package = Join-Path $feed 'penghou.mutationharness.tool.0.1.0-preview.6.nupkg'
$url = 'https://api.nuget.org/v3-flatcontainer/penghou.mutationharness.tool/0.1.0-preview.6/penghou.mutationharness.tool.0.1.0-preview.6.nupkg'
Invoke-WebRequest -Uri $url -OutFile $package
$sha256 = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
$sha512 = (Get-FileHash -LiteralPath $package -Algorithm SHA512).Hash
if ($sha256 -cne '82BC831EF519BE64C5D13A3B57CB1BEBE198A58ABB9A3C39F604A76E380F3B0B' -or
    $sha512 -cne '00A9672BE38CBF02CE3D193C1BF67C66138D77A84B3C22396D6A2EB4F013DF550CE5A281524A5B1BDB63BBBB22617D0DBDDBA676963024E8ABA1D93724145BDF') {
    throw 'The downloaded harness differs from the qualified registry archive.'
}
$config = Join-Path $results 'NuGet.Config'
$escapedFeed = [Security.SecurityElement]::Escape($feed)
@"
<configuration>
  <packageSources><clear /><add key="qualified" value="$escapedFeed" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
  <packageSourceMapping><packageSource key="qualified"><package pattern="Penghou.MutationHarness.Tool" /></packageSource><packageSource key="nuget.org"><package pattern="*" /></packageSource></packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $config

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE) { throw "dotnet failed ($LASTEXITCODE): $args" }
}

function Invoke-Harness([string] $receipt, [int] $expected, [string[]] $arguments) {
    & "$tools/mh.exe" @arguments --json | Set-Content -LiteralPath $receipt
    if ($LASTEXITCODE -ne $expected) { throw "Harness returned $LASTEXITCODE, expected $expected. See $receipt." }
}

Invoke-Dotnet tool install Penghou.MutationHarness.Tool --version 0.1.0-preview.6 --tool-path $tools --configfile $config
Invoke-Dotnet tool install dotnet-stryker --version 4.2.0 --tool-path $tools --configfile $config
Invoke-Dotnet --info | Set-Content -LiteralPath "$results/dotnet-info.txt"
Invoke-Harness "$results/harness-version.json" 0 @('version')
Invoke-Harness "$results/harness-controls.json" 0 @('controls')
@{ commit = $commit; engine = 'Stryker.NET 4.2.0'; framework = 'net8.0'; sha256 = $sha256; sha512 = $sha512 } |
    ConvertTo-Json | Set-Content -LiteralPath "$results/execution.json"

$campaigns = @(
    @{ id = 'runtime-retry'; project = 'Mamag.Runtime'; test = 'runtime'; source = 'RetryPolicy.cs' },
    @{ id = 'language-directory-store'; project = 'Mamag.Language'; test = 'language'; source = 'DirectoryWorkflowDefinitionStore.cs' }
)
$failures = [Collections.Generic.List[string]]::new()
foreach ($campaign in $campaigns) {
    $cell = Join-Path $results $campaign.id
    New-Item -ItemType Directory -Path $cell | Out-Null
    $settings = Join-Path $cell 'stryker-config.json'
    @{ 'stryker-config' = @{
        project = "$($campaign.project).csproj"; 'target-framework' = 'net8.0'; reporters = @('json', 'cleartext')
        mutate = @("**/$($campaign.source)"); concurrency = 2; 'mutation-level' = 'standard'
        'break-on-initial-test-failure' = $true
    } } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $settings
    $configDigest = (Get-FileHash -LiteralPath $settings -Algorithm SHA256).Hash.ToLowerInvariant()
    Push-Location -LiteralPath "$PSScriptRoot/mutation-tests/$($campaign.test)"
    try {
        & "$tools/dotnet-stryker.exe" --config-file $settings 2>&1 | Tee-Object -FilePath "$cell/engine.log" | Out-Host
        $status = $LASTEXITCODE
        @{ status = $status; commit = $commit; source = "src/$($campaign.project)/$($campaign.source)"; configSha256 = $configDigest } |
            ConvertTo-Json | Set-Content -LiteralPath "$cell/engine-status.json"
        $reports = @(Get-ChildItem -LiteralPath 'StrykerOutput' -Recurse -File -Filter 'mutation-report.json' -ErrorAction SilentlyContinue)
        if ($status -ne 0 -or $reports.Count -ne 1) { throw "Native engine exit $status with $($reports.Count) fresh reports." }
        $raw = "$cell/mutation-report.json"
        $normalized = "$cell/normalized.json"
        Copy-Item -LiteralPath $reports[0].FullName -Destination $raw
        Invoke-Harness "$cell/normalization.json" 0 @('normalize', '--input', $raw, '--campaign', $campaign.id, '--config-hash', $configDigest, '--output', $normalized)
        Invoke-Harness "$cell/independent-reconciliation.json" 0 @('reconcile', '--input', $normalized, '--raw', $raw)
        Invoke-Harness "$cell/seal.json" 0 @('seal', '--input', $normalized, '--raw', $raw, '--campaign', $campaign.id, '--project', $campaign.project)
        $seal = "$cell/mutation-evidence/$($campaign.id)/evidence-manifest.json"
        Invoke-Harness "$cell/verification.json" 0 @('verify', '--manifest', $seal)

        $bad = "$cell/control-missing-mutant.json"
        $native = Get-Content -Raw -LiteralPath $raw | ConvertFrom-Json -AsHashtable
        $entry = $native.files.Values | Where-Object { $_.mutants.Count } | Select-Object -First 1
        if (!$entry) { throw 'Cannot run the missing-mutant control on an empty population.' }
        $entry.mutants = @($entry.mutants | Select-Object -Skip 1)
        $native | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $bad
        Invoke-Harness "$cell/control-reconciliation.json" 2 @('reconcile', '--input', $normalized, '--raw', $bad)
        $population = (Get-Content -Raw -LiteralPath "$cell/normalization.json" | ConvertFrom-Json).data.population
        if ($population.killed -eq 0) { throw 'No known executable mutant was killed. The effectiveness result is not admitted.' }
    } catch {
        $failures.Add("$($campaign.id): $($_.Exception.Message)")
    } finally { Pop-Location }
}
if ($failures.Count) {
    $failures | Set-Content -LiteralPath "$results/campaign-failures.txt"
    throw ($failures -join [Environment]::NewLine)
}
# The script intentionally observes a non-zero native exit in each negative control.
# Only fully verified campaigns reach this point.
$global:LASTEXITCODE = 0
