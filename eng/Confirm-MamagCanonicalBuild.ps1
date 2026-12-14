#Requires -Version 7.0
param([string] $InfoFile)

$ErrorActionPreference = 'Stop'
if ($InfoFile) {
    $information = Get-Content -Raw -LiteralPath $InfoFile
} else {
    $information = dotnet --info | Out-String
    if ($LASTEXITCODE) { throw 'Could not identify the canonical build toolchain.' }
}
if ($information -notmatch '(?m)^ Version:\s+11\.0\.100\s*$' -or
    $information -notmatch '(?m)^ OS Name:\s+ubuntu\s*$' -or
    $information -notmatch '(?m)^ OS Version:\s+26\.04\s*$' -or
    $information -notmatch '(?m)^ RID:\s+linux-x64\s*$') {
    throw 'Canonical package builds require Ubuntu 26.04, Linux x64 and .NET SDK 11.0.100.'
}
