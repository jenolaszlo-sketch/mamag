#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('All', 'Runtime', 'Language')][string] $Component = 'All',
    [string] $ResultsDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$ResultsDirectory) { $ResultsDirectory = Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/mamag' }
$results = [IO.Path]::GetFullPath($ResultsDirectory)
$solution = switch ($Component) {
    'Runtime' { 'Mamag.Runtime.slnx' }
    'Language' { 'Mamag.Language.slnx' }
    default { 'Mamag.slnx' }
}

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE) { throw "dotnet $($args -join ' ') failed ($LASTEXITCODE)." }
}

Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    Invoke-DotNet restore $solution
    Invoke-DotNet build $solution -c Release --no-restore
    Invoke-DotNet format $solution --verify-no-changes --no-restore
    Invoke-DotNet test $solution -c Release --no-build --no-restore --logger trx `
        --blame-hang-timeout 5m --blame-hang-dump-type none --results-directory $results
}
finally { Pop-Location }
