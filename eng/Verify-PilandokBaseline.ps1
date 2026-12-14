#Requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string] $ResultsDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $ResultsDirectory | Out-Null
$directory = (Resolve-Path -LiteralPath $ResultsDirectory).Path
$baseline = Get-Content -Raw -LiteralPath "$PSScriptRoot/pilandok-baseline.json" | ConvertFrom-Json -AsHashtable
Copy-Item -LiteralPath "$PSScriptRoot/fixtures/PilandokBaseline.cs" -Destination "$directory/Program.cs"
$project = "$directory/Fixture.csproj"
$references = foreach ($package in $baseline.packages) {
    '    <PackageReference Include="{0}" Version="[0.1.0-preview.7]" />' -f $package.id
}
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFrameworks>net8.0;net10.0</TargetFrameworks>
    <Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs" />
$($references -join "`n")
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $project
@'
<configuration>
  <packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
</configuration>
'@ | Set-Content -LiteralPath "$directory/NuGet.Config"
$cache = Join-Path $directory 'cache'
& dotnet restore $project --configfile "$directory/NuGet.Config" --packages $cache
if ($LASTEXITCODE) { throw 'Published Pilandok package restore failed.' }
$assetsPath = "$directory/obj/project.assets.json"
$assets = Get-Content -Raw -LiteralPath $assetsPath | ConvertFrom-Json -AsHashtable
Copy-Item -LiteralPath $assetsPath -Destination "$directory/assets.json"
foreach ($package in $baseline.packages) {
    $id = $package.id.ToLowerInvariant()
    if ((Get-FileHash -LiteralPath "$cache/$id/0.1.0-preview.7/$id.0.1.0-preview.7.nupkg").Hash -ine $package.sha256) {
        throw "The restored published Pilandok archive differs: $id"
    }
}
foreach ($tfm in 'net8.0', 'net10.0') {
    foreach ($pin in $baseline.historicalClosure.GetEnumerator()) {
        if ($assets.targets[$tfm]["$($pin.Key)/$($pin.Value)"].type -ne 'package') {
            throw "Published Pilandok historical package closure differs on ${tfm}: $($pin.Key)."
        }
    }
    if ($assets.targets[$tfm].Keys -like 'Mamag.*') { throw 'Published Pilandok baseline resolved a Mamag candidate package.' }
}
& dotnet build $project -c Release --no-restore
if ($LASTEXITCODE) { throw 'Published Pilandok consumer build failed.' }
foreach ($tfm in 'net8.0', 'net10.0') {
    $assemblies = @($baseline.packages.id)
    & dotnet "$directory/bin/Release/$tfm/Fixture.dll" @assemblies | Tee-Object -FilePath "$directory/$tfm.json"
    if ($LASTEXITCODE) { throw "Published Pilandok package loading failed for $tfm." }
}
