#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PackageDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string] $Commit,
    [Parameter(Mandatory)][string] $OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Reflection.Metadata
$sourceLinkId = [Guid]'cc110556-a091-4d38-9fec-25ab9a351a6a'
$url = "https://raw.githubusercontent.com/jenolaszlo-sketch/mamag/$Commit/"
$proof = foreach ($file in Get-ChildItem -LiteralPath $PackageDirectory -Filter '*.snupkg' -File | Sort-Object Name) {
    $archive = [IO.Compression.ZipFile]::OpenRead($file.FullName)
    try {
        $symbols = @($archive.Entries | Where-Object FullName -Match '^lib/net(?:8|10)\.0/[^/]+\.pdb$')
        if ($symbols.Count -lt 1) { throw "No supported Portable PDBs in $($file.Name)." }
        foreach ($symbol in $symbols) {
            $input = $symbol.Open()
            $buffer = [IO.MemoryStream]::new()
            try {
                $input.CopyTo($buffer)
                $buffer.Position = 0
                $provider = [Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream(
                    $buffer, [Reflection.Metadata.MetadataStreamOptions]::LeaveOpen, 0)
                try {
                    $reader = $provider.GetMetadataReader([Reflection.Metadata.MetadataReaderOptions]::Default, $null)
                    $maps = @(foreach ($handle in $reader.CustomDebugInformation) {
                        $record = $reader.GetCustomDebugInformation($handle)
                        if ($reader.GetGuid($record.Kind) -eq $sourceLinkId) {
                            [Text.Encoding]::UTF8.GetString($reader.GetBlobBytes($record.Value)) | ConvertFrom-Json -AsHashtable
                        }
                    })
                    if ($maps.Count -ne 1 -or !$maps[0].documents.Count) {
                        throw "Missing unique Source Link data in $($file.Name)/$($symbol.FullName)."
                    }
                    foreach ($mapping in $maps[0].documents.Values) {
                        if (!$mapping.StartsWith($url, [StringComparison]::Ordinal)) {
                            throw "Unexpected Source Link revision in $($file.Name)/$($symbol.FullName)."
                        }
                    }
                    [ordered]@{ archive = $file.Name; entry = $symbol.FullName; map = $maps[0].documents }
                } finally { $provider.Dispose() }
            } finally {
                $buffer.Dispose()
                $input.Dispose()
            }
        }
    } finally { $archive.Dispose() }
}
if (!$proof) { throw 'No symbol archive evidence was produced.' }
ConvertTo-Json -InputObject @($proof) -Depth 8 | Set-Content -LiteralPath $OutputPath
