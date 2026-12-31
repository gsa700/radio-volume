<#
.SYNOPSIS
  Rebuild Radio Volume into a single .exe and update the installed copy.

.DESCRIPTION
  Builds a one-file windowed exe with `dotnet publish` into dist\, then (unless
  -NoDeploy) stops the running instance, overwrites the installed exe in
  %LOCALAPPDATA%\Programs\RadioVolume\, and relaunches it.

  Settings live in %APPDATA%\RadioVolume\settings.json and are never touched.
  The install path stays the same, so "Start with Windows" and the Windows 11
  tray-visibility toggle keep working across updates.

.EXAMPLE
  .\build.ps1            # build + update your install
  .\build.ps1 -NoDeploy  # just build into dist\

.NOTES
  Radio Volume - Copyright (C) 2026 David Erickson
  SPDX-License-Identifier: GPL-3.0-or-later
#>
param([switch]$NoDeploy)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

Write-Host "==> Building exe (dotnet publish)" -ForegroundColor Cyan
dotnet publish RadioVolume.csproj -c Release -o dist --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Build failed (dotnet publish exit code $LASTEXITCODE)" }

$built = Join-Path $root "dist\RadioVolume.exe"
if (-not (Test-Path $built)) { throw "Build failed: $built not found" }
$kb = [math]::Round((Get-Item $built).Length / 1KB)
$version = (Get-Item $built).VersionInfo.ProductVersion -replace '\+.*$', ''
Write-Host "==> Built $built (v$version, $kb KB)" -ForegroundColor Green

if ($NoDeploy) { Write-Host "==> -NoDeploy set; skipping install."; return }

$dest = Join-Path $env:LOCALAPPDATA "Programs\RadioVolume\RadioVolume.exe"
Write-Host "==> Deploy target: $dest" -ForegroundColor DarkGray

Write-Host "==> Stopping running instance" -ForegroundColor Cyan
Get-Process RadioVolume -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
Copy-Item $built $dest -Force
# Launched through Explorer so the app always runs as an ordinary desktop program, as it does at sign-in.
# Started directly from a terminal that belongs to a packaged (MSIX) app, it would inherit that app's
# private, redirected copy of %APPDATA% and read different settings from the ones used at sign-in.
Start-Process explorer.exe -ArgumentList "`"$dest`""
Write-Host "==> Updated and relaunched: $dest" -ForegroundColor Green
Write-Host "    (settings in %APPDATA%\RadioVolume preserved)"
