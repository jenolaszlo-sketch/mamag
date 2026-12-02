[CmdletBinding()]
param(
    [ValidateSet('All', 'Zhinu', 'Fuwen')]
    [string] $Component = 'All',

    [string] $ResultsDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$fuwen = Join-Path $repository 'components/fuwen'
if (-not $ResultsDirectory) {
    $ResultsDirectory = Join-Path $repository 'artifacts/mamag'
}
$results = [IO.Path]::GetFullPath($ResultsDirectory)

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($args -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Restore-WithPublicZhinu([string] $Solution) {
    $receiptPath = Join-Path $results 'zhinu-public-baseline.json'
    & "$fuwen/eng/Verify-PublicZhinuBaseline.ps1" -OutputDirectory (Join-Path $results 'public-zhinu') -ReceiptPath $receiptPath
    $baseline = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json
    Invoke-DotNet restore $Solution --configfile components/fuwen/NuGet.config --force

    $fuwenProjects = @(
        'src/Penghou.Fuwen.Zhinu'
        'tests/Penghou.Fuwen.GroupProcessProbe'
        'tests/Penghou.Fuwen.Zhinu.Tests'
    )
    foreach ($project in $fuwenProjects) {
        $assets = Get-Content -LiteralPath "$fuwen/$project/obj/project.assets.json" -Raw | ConvertFrom-Json
        $zhinuLibraries = @($assets.libraries.PSObject.Properties | Where-Object Name -Like 'Penghou.Zhinu*')
        if ("Penghou.Zhinu/$($baseline.Version)" -notin $zhinuLibraries.Name) {
            throw "$project did not resolve the public Zhinu baseline."
        }
        foreach ($library in $zhinuLibraries) {
            $id, $version = $library.Name -split '/', 2
            $package = $baseline.Packages | Where-Object Id -EQ $id
            if ($library.Value.type -ne 'package' -or $version -ne $baseline.Version -or -not $package) {
                throw "$project resolved unexpected Zhinu dependency $($library.Name)."
            }
            $archive = foreach ($folder in $assets.packageFolders.PSObject.Properties.Name) {
                $path = Join-Path $folder "$($library.Value.path)/$($package.Nupkg.ToLowerInvariant())"
                if (Test-Path -LiteralPath $path -PathType Leaf) { $path }
            }
            if (@($archive).Count -ne 1 -or (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $package.NupkgSha256) {
                throw "$project resolved an archive that differs from the signed public baseline for $($library.Name)."
            }
        }
    }
}

$suites = [ordered]@{}
if ($Component -ne 'Fuwen') { $suites['zhinu'] = 'Penghou.Zhinu.slnx' }
if ($Component -ne 'Zhinu') { $suites['fuwen'] = 'components/fuwen/Penghou.Fuwen.slnx' }
$buildSolution = if ($Component -eq 'All') { 'Mamag.slnx' } else { @($suites.Values)[0] }

Push-Location $repository
try {
    if ($Component -eq 'Zhinu') {
        Invoke-DotNet restore $buildSolution
    } else {
        Restore-WithPublicZhinu $buildSolution
    }
    Invoke-DotNet build $buildSolution -c Release --no-restore
    foreach ($suite in $suites.Keys) {
        $solution = $suites[$suite]
        Invoke-DotNet format $solution --verify-no-changes --no-restore
        Invoke-DotNet test $solution -c Release --no-build --no-restore --logger trx --logger 'console;verbosity=normal' --blame-hang-timeout 5m --blame-hang-dump-type none --results-directory (Join-Path $results $suite)
    }
}
finally {
    Pop-Location
}
