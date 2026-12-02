#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Source', 'Consumer')][string] $Mode,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [Parameter(Mandatory)][string] $OutputPath,
    [string[]] $PackageDirectories
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$projects = if ($Mode -eq 'Source') {
    'Penghou.Fuwen.Zhinu.Tests', 'Penghou.Fuwen.GroupProcessProbe'
} else {
    'Penghou.Fuwen.MarangConsumer.Tests', 'Penghou.Fuwen.ReviewConsumer.Tests'
}

function Read-ArchiveHash([string] $Path, [string] $Entry) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $asset = $archive.GetEntry($Entry)
        if ($null -eq $asset) { throw "Missing $Entry in $Path" }
        $stream = $asset.Open()
        try {
            return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
        } finally { $stream.Dispose() }
    } finally { $archive.Dispose() }
}

$archives = @{}
foreach ($directory in $PackageDirectories) {
    foreach ($file in Get-ChildItem -LiteralPath $directory -Filter '*.nupkg' -File) {
        if ($file.Name -notmatch '^(Penghou\.(?:Zhinu|Fuwen)(?:\.[A-Za-z]+)*)\.\d') {
            throw "Unexpected archive $($file.Name)"
        }
        $id = $Matches[1]
        if ($archives.ContainsKey($id)) { throw "Duplicate archive for $id" }
        $archives[$id] = $file.FullName
    }
}
if ($Mode -eq 'Consumer' -and $archives.Count -ne 11) { throw 'Expected both exact package closures' }

$cells = @{}
$checked = @()
foreach ($file in Get-ChildItem -LiteralPath $EvidenceDirectory -Filter '*.jsonl' -File) {
    $events = @(Get-Content -LiteralPath $file.FullName | ForEach-Object { $_ | ConvertFrom-Json })
    $project = @($events.name | Where-Object { $_ -in $projects } | Sort-Object -Unique)
    if (!$project) { continue }
    if ($project.Count -ne 1) { throw "Mixed test suites in $($file.Name)" }
    $framework = $events[0].framework
    $relative = "components/fuwen/tests/$($project[0])/bin/Release/$framework"
    $bin = Join-Path $root $relative
    foreach ($entry in $events) {
        if ($entry.kind -ne 'managed') { continue }
        $isZhinu = $entry.name -in 'Penghou.Zhinu', 'Penghou.Zhinu.Sqlite'
        if (!$isZhinu -and !($Mode -eq 'Consumer' -and $archives.ContainsKey($entry.name))) { continue }
        $expectPath = Join-Path $bin "$($entry.name).dll"
        if ($entry.path -ne $expectPath.Replace('/', [IO.Path]::DirectorySeparatorChar)) {
            throw "Unexpected loaded path $($entry.path) for $($project[0])"
        }
        $expectedHash = if ($Mode -eq 'Source') {
            (Get-FileHash -LiteralPath "$root/src/$($entry.name)/bin/Release/$framework/$($entry.name).dll" -Algorithm SHA256).Hash
        } else {
            Read-ArchiveHash $archives[$entry.name] "lib/$framework/$($entry.name).dll"
        }
        if ($entry.sha256 -ine $expectedHash) { throw "Loaded $($entry.name) differs from its $Mode provenance." }
    }

    $required = @('Penghou.Zhinu', 'Penghou.Zhinu.Sqlite', 'Microsoft.Data.Sqlite', 'SQLitePCLRaw.core', 'SQLitePCLRaw.provider.e_sqlite3')
    $key = "$($project[0])/$framework"
    if (@($required | Where-Object { $_ -notin $events.name }).Count -eq 0) {
        $cells[$key] = $true
        $checked += [ordered]@{
            project = $project[0]; framework = $framework; receipt = $file.Name
            native_sqlite = @($events | Where-Object kind -EQ 'native')
            managed = @($events | Where-Object kind -EQ 'managed')
        }
    }
}
foreach ($project in $projects) {
    foreach ($framework in 'net8.0', 'net10.0') {
        if (!$cells.ContainsKey("$project/$framework")) {
            throw "No complete $Mode load evidence for $project/$framework"
        }
    }
}
[ordered]@{mode = $Mode; cells = @($cells.Keys | Sort-Object); processes = $checked} |
    ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $OutputPath -Encoding utf8
