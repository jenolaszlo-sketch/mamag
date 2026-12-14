#Requires -Version 7.0
param([Parameter(Mandatory)][string] $ArchiveDirectory, [Parameter(Mandatory)][string] $OutputPath,
      [Parameter(Mandatory)][string] $PackageVersion)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Reflection.Metadata
$suffix = ".$PackageVersion.nupkg"
$report = foreach ($archive in Get-ChildItem -LiteralPath $ArchiveDirectory -Filter '*.nupkg' -File | Sort-Object Name) {
    if (!$archive.Name.EndsWith($suffix, [StringComparison]::Ordinal)) { throw "Unexpected archive version: $($archive.Name)." }
    $package = $archive.Name.Substring(0, $archive.Name.Length - $suffix.Length)
    $zip = [IO.Compression.ZipFile]::OpenRead($archive.FullName)
    try {
        foreach ($entry in $zip.Entries | Where-Object FullName -Match '^lib/net(?:8|10)\.0/[^/]+\.dll$') {
            $input = $entry.Open()
            $buffer = [IO.MemoryStream]::new()
            try {
                $input.CopyTo($buffer)
                $buffer.Position = 0
                $pe = [Reflection.PortableExecutable.PEReader]::new($buffer, [Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
                try {
                    $reader = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe,
                        [Reflection.Metadata.MetadataReaderOptions]::Default, $null)
                    $assembly = $reader.GetAssemblyDefinition()
                    $name = $reader.GetString($assembly.Name)
                    $version = $assembly.Version.ToString()
                    $expected = if ($package.StartsWith('Mamag.Runtime', [StringComparison]::Ordinal)) { '0.2.0.0' } else { '0.1.0.0' }
                    if ($name -cne $package -or $version -cne $expected) { throw "Unexpected CLR identity for $($entry.FullName)." }
                    $badNamespaces = @(foreach ($handle in $reader.TypeDefinitions) {
                        $type = $reader.GetTypeDefinition($handle)
                        $namespace = $reader.GetString($type.Namespace)
                        if ($namespace -match '^Penghou\.(Zhinu|Fuwen)\b') { $namespace }
                    })
                    if ($badNamespaces.Count) { throw "Unexpected historical type namespaces in $($entry.FullName)." }
                    [ordered]@{
                        package = $package
                        entry = $entry.FullName
                        assembly = $name
                        assembly_version = $version
                        sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($buffer.ToArray())).ToLowerInvariant()
                    }
                } finally { $pe.Dispose() }
            } finally {
                $buffer.Dispose()
                $input.Dispose()
            }
        }
    } finally { $zip.Dispose() }
}
if (@($report).Count -ne 22) { throw 'Expected managed assemblies across eleven packages and two frameworks.' }
ConvertTo-Json -InputObject @($report) -Depth 6 | Set-Content -LiteralPath $OutputPath
