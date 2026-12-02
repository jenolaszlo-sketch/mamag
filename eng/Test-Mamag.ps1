[CmdletBinding()]
param(
    [ValidateSet('All', 'Zhinu', 'Fuwen')]
    [string] $Component = 'All',

    [string] $ResultsDirectory,

    [string[]] $FuwenTestEnvironment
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

function Verify-FuwenSourceGraph {
    $expected = @{
        'Penghou.Fuwen.Zhinu' = @('Penghou.Zhinu')
        'Penghou.Fuwen.GroupProcessProbe' = @('Penghou.Zhinu', 'Penghou.Zhinu.Sqlite')
        'Penghou.Fuwen.Zhinu.Tests' = @('Penghou.Zhinu', 'Penghou.Zhinu.Sqlite')
    }
    $assetResults = Join-Path $results 'source-assets'
    New-Item -ItemType Directory -Path $assetResults -Force | Out-Null
    [xml] $solution = Get-Content -Raw -LiteralPath "$fuwen/Penghou.Fuwen.slnx"
    foreach ($project in $solution.SelectNodes('//Project')) {
        $path = $project.GetAttribute('Path')
        $name = [IO.Path]::GetFileNameWithoutExtension($path)
        $directory = Join-Path $fuwen (Split-Path -Parent $path)
        $assetPath = Join-Path $directory 'obj/project.assets.json'
        $assets = Get-Content -Raw -LiteralPath $assetPath | ConvertFrom-Json -AsHashtable
        $libraries = @($assets.libraries.GetEnumerator() | Where-Object Key -Like 'Penghou.Zhinu/*')
        $libraries += @($assets.libraries.GetEnumerator() | Where-Object Key -Like 'Penghou.Zhinu.*/*')
        $references = @()
        foreach ($library in $libraries) {
            $id = ($library.Key -split '/', 2)[0]
            if ($library.Value.type -ne 'project') { throw "$name resolved published $($library.Key) in the source lane." }
            $actual = [IO.Path]::GetFullPath((Join-Path $directory $library.Value.msbuildProject))
            $canonical = [IO.Path]::GetFullPath("$repository/src/$id/$id.csproj")
            if ($actual -ne $canonical) { throw "$name resolved $id from $actual." }
            $references += $id
        }
        if ((($references | Sort-Object) -join ',') -ne (($expected[$name] | Sort-Object) -join ',')) {
            throw "$name has unexpected Zhinu project dependencies: $($references -join ', ')."
        }
        foreach ($target in 'net8.0', 'net10.0') {
            foreach ($library in $libraries) {
                if ($assets.targets[$target][$library.Key].type -ne 'project') {
                    throw "$name/$target does not use a project for $($library.Key)."
                }
            }
        }
        Copy-Item -LiteralPath $assetPath -Destination "$assetResults/$name.json"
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
        Invoke-DotNet restore $buildSolution --configfile components/fuwen/NuGet.config --force "-p:MamagUsePublishedZhinu=false"
        Verify-FuwenSourceGraph
    }
    Invoke-DotNet build $buildSolution -c Release --no-restore "-p:MamagUsePublishedZhinu=false"
    foreach ($suite in $suites.Keys) {
        $solution = $suites[$suite]
        Invoke-DotNet format $solution --verify-no-changes --no-restore
        $environmentOptions = @()
        if ($suite -eq 'fuwen') {
            foreach ($variable in $FuwenTestEnvironment) { $environmentOptions += '--environment', $variable }
        }
        Invoke-DotNet test $solution -c Release --no-build --no-restore --logger trx --logger 'console;verbosity=normal' --blame-hang-timeout 5m --blame-hang-dump-type none --results-directory (Join-Path $results $suite) @environmentOptions "-p:MamagUsePublishedZhinu=false"
    }
}
finally {
    Pop-Location
}
