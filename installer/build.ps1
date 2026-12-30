<#
  Builds the Windows Release installer and portable ZIP (all on D: drive if tools exist in .tools/).
  Outputs:
    dist\TraceMe-Setup-<version>.exe
    dist\TraceMe-Portable-<version>-win-x64.zip
#>
param([string]$Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

if (-not $Version) {
    $Version = ([xml](Get-Content src\TraceMe.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
Write-Host "Building TraceMe CS2 Enhanced v$Version"

# Prefer portable D-drive toolchain when present
$localDotnet = Join-Path $root '.tools\dotnet\dotnet.exe'
$dotnet = if (Test-Path $localDotnet) {
    $env:DOTNET_ROOT = Join-Path $root '.tools\dotnet'
    $env:NUGET_PACKAGES = Join-Path $root '.tools\nuget'
    $env:DOTNET_CLI_HOME = Join-Path $root '.tools\dotnet-home'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $localDotnet
} else {
    (Get-Command dotnet -ErrorAction Stop).Source
}

$distDir = Join-Path $root 'dist'
$publish = Join-Path $root 'artifacts\publish'
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

& $dotnet publish src -c Release -r win-x64 --self-contained true -p:Version=$Version -o $publish
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

# Build portable ZIP (includes portable-mode marker so data stays in ./data next to TraceMe.exe)
$portableStage = Join-Path $root 'artifacts\portable-stage'
if (Test-Path $portableStage) { Remove-Item $portableStage -Recurse -Force }
Copy-Item -Path $publish -Destination $portableStage -Recurse
Copy-Item -Path (Join-Path $root 'LICENSE') -Destination $portableStage -Force
Copy-Item -Path (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination $portableStage -Force
New-Item -ItemType File -Path (Join-Path $portableStage 'portable-mode') -Force | Out-Null
$zipPath = Join-Path $distDir "TraceMe-Portable-$Version-win-x64.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$portableStage\*" -DestinationPath $zipPath -CompressionLevel Optimal
Remove-Item $portableStage -Recurse -Force

# Locate Inno Setup compiler
$iscc = @(
    (Join-Path $root '.tools\InnoSetup\ISCC.exe'),
    (Get-Command iscc -ErrorAction SilentlyContinue).Source,
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup (ISCC.exe) was not found.' }

& $iscc "/DAppVersion=$Version" "/DSourceDir=$publish" (Join-Path $PSScriptRoot 'TraceMe.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }

Get-ChildItem $distDir | Where-Object { $_.Name -like "TraceMe-*$Version*" } | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,2)}}
