# Builds installer\Output\Snowfall-Setup-<version>.exe: publishes Snowfall self-contained (no .NET install needed on
# the target PC), draws the installer art and compiles Snowfall.iss.
# Needs the .NET 8 SDK and Inno Setup 6.7+ (https://jrsoftware.org/isinfo.php).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$csproj = Join-Path $root 'Snowfall\Snowfall.csproj'
$publish = Join-Path $PSScriptRoot 'publish'

if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
dotnet publish $csproj -c Release -r win-x64 --self-contained true -o $publish
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

& (Join-Path $PSScriptRoot 'make-art.ps1')

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found' }
$version = ([xml](Get-Content $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
& $iscc "/DAppVersion=$version" (Join-Path $PSScriptRoot 'Snowfall.iss')
if ($LASTEXITCODE) { throw 'Inno Setup failed' }
