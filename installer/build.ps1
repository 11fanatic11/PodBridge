# Builds artifacts\PodBridge-Setup-<version>.exe. Needs the .NET 8 SDK and Inno Setup 6.3 or newer.
param([switch]$TestBuild)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 was not found. Install it from https://jrsoftware.org/isdl.php' }

[xml]$project = Get-Content "$root\App\PodBridge.csproj"
$version = "$($project.Project.PropertyGroup.Version)".Trim()

$publish = "$root\artifacts\publish"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

# Self-contained: people who install it do not need .NET.
dotnet publish "$root\App\PodBridge.csproj" -c Release -r win-x64 --self-contained true -o $publish --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

$options = @("/DVersion=$version", '/Q')
if ($TestBuild) { $options += '/DTestBuild=1' }
& $iscc @options "$PSScriptRoot\PodBridge.iss"
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }

Get-ChildItem "$root\artifacts\*.exe" | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
