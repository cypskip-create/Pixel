<#
.SYNOPSIS
  Builds Pixel directly as an immediately runnable desktop application
  under %LOCALAPPDATA%\Programs\Pixel\Pixel.exe (matching JervisTerminal)
  with NO installer wizard or setup step.

.DESCRIPTION
  1. Cleanly closes any running Pixel.exe / PixelNative.exe so files update in place.
  2. Compiles main/preload/renderer, PixelNative.exe, and the bundled Python 3.12 runtime.
  3. Runs electron-builder in direct unpacked mode (--win --dir --publish never)
     into release\win-unpacked\.
  4. Removes any stray setup/installer/portable/zip artifacts from release\.
  5. Clears any Mark-of-the-Web (Zone.Identifier) streams and promotes integrity level
     to Medium (avoiding inherited Low Mandatory Level from sandboxed workspaces).
  6. Mirrors release\win-unpacked\ directly into %LOCALAPPDATA%\Programs\Pixel\
     (clean per-user app directory outside OneDrive with normal Medium integrity).
  7. Refreshes Desktop, Start Menu, and workspace Pixel.lnk shortcuts pointing
     directly to %LOCALAPPDATA%\Programs\Pixel\Pixel.exe.
#>
[CmdletBinding()]
param(
  [switch]$WithVoice,
  [switch]$Launch
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$releaseDir = Join-Path $repoRoot 'release'
$unpackedDir = Join-Path $releaseDir 'win-unpacked'
$unpackedExe = Join-Path $unpackedDir 'Pixel.exe'
$localAppDir = Join-Path $env:LOCALAPPDATA 'Programs\Pixel'
$localAppExe = Join-Path $localAppDir 'Pixel.exe'

function Invoke-Step {
  param(
    [string]$Label,
    [scriptblock]$Action
  )
  Write-Host "[build:app] $Label..."
  & $Action
  if ($LASTEXITCODE -ne 0) {
    throw "Step failed ($Label) with exit code $LASTEXITCODE."
  }
}

# 1. Stop any running Pixel processes so both release\win-unpacked and %LOCALAPPDATA%\Programs\Pixel update cleanly.
$prefixes = @(
  ($unpackedDir.TrimEnd('\') + '\'),
  ($localAppDir.TrimEnd('\') + '\')
)
$running = Get-Process -ErrorAction SilentlyContinue | Where-Object {
  if ($_.ProcessName -in @('Pixel', 'PixelNative')) { return $true }
  if (-not $_.Path) { return $false }
  foreach ($pref in $prefixes) {
    if ($_.Path.StartsWith($pref, [System.StringComparison]::OrdinalIgnoreCase)) { return $true }
  }
  return $false
}
if ($running) {
  Write-Host '[build:app] Stopping running Pixel instance(s) before updating in place...'
  foreach ($proc in $running) {
    try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch {}
  }
  Start-Sleep -Milliseconds 900
}

# Remove any legacy installer artifacts if present.
if (Test-Path -LiteralPath $releaseDir) {
  Get-ChildItem -LiteralPath $releaseDir -File -ErrorAction SilentlyContinue | Where-Object {
    $_.Name -match '^(Pixel-Setup-|Pixel-Portable-|Pixel-Windows-Unpacked-|builder-debug\.yml)'
  } | ForEach-Object {
    Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue
  }
}

Push-Location $repoRoot
try {
  Invoke-Step 'Building main, preload, renderer, and app icon' { npm run build }
  Invoke-Step 'Compiling PixelNative.exe' { npm run build:native }
  Invoke-Step 'Ensuring bundled Python 3.12 runtime' { npm run build:python-runtime }

  if ($WithVoice) {
    Invoke-Step 'Building optional frozen voice worker' { npm run build:voice-worker }
  }

  $ebCli = Join-Path $repoRoot 'node_modules\electron-builder\out\cli\cli.js'
  Invoke-Step 'Packaging direct unpacked desktop app (release\win-unpacked\Pixel.exe)' {
    & node $ebCli --win --dir --publish never
  }
} finally {
  Pop-Location
}

if (-not (Test-Path -LiteralPath $unpackedExe)) {
  throw "Expected built desktop executable not found at $unpackedExe"
}

# Remove builder-debug.yml if electron-builder wrote it.
$debugYml = Join-Path $releaseDir 'builder-debug.yml'
if (Test-Path -LiteralPath $debugYml) {
  Remove-Item -LiteralPath $debugYml -Force -ErrorAction SilentlyContinue
}

# Clear any Mark-of-the-Web streams and promote release\win-unpacked to Medium integrity.
Write-Host '[build:app] Setting Medium integrity level and clearing Zone.Identifier streams...'
Get-ChildItem -LiteralPath $unpackedDir -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object {
  try { Unblock-File -LiteralPath $_.FullName -ErrorAction SilentlyContinue } catch {}
}
& icacls $unpackedDir /setintegritylevel "(OI)(CI)M" /T /C /Q | Out-Null

# Mirror directly into %LOCALAPPDATA%\Programs\Pixel (clean local path outside OneDrive,
# normal Medium integrity, matching JervisTerminal).
$activeAppDir = $unpackedDir
$activeExePath = $unpackedExe
try {
  New-Item -ItemType Directory -Force -Path $localAppDir | Out-Null
  Write-Host "[build:app] Syncing built app directly to $localAppDir..."
  & robocopy $unpackedDir $localAppDir /MIR /NFL /NDL /NJH /NJS /NC /NS /NP /R:2 /W:1 | Out-Null
  # robocopy exit codes 0..7 indicate success; >= 8 indicates failure.
  if ($LASTEXITCODE -ge 8) {
    throw "robocopy exited with code $LASTEXITCODE"
  }
  Get-ChildItem -LiteralPath $localAppDir -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object {
    try { Unblock-File -LiteralPath $_.FullName -ErrorAction SilentlyContinue } catch {}
  }
  # Ensure clean inherited Medium integrity (no Low Mandatory Level).
  & icacls $localAppDir /reset /T /C /Q | Out-Null
  if (Test-Path -LiteralPath $localAppExe) {
    $activeAppDir = $localAppDir
    $activeExePath = $localAppExe
  }
} catch {
  Write-Warning "[build:app] Could not sync to $localAppDir ($($_.Exception.Message)); falling back to $unpackedExe"
}

# Refresh direct launch shortcuts pointing straight to Pixel.exe.
function Set-PixelShortcut {
  param([string]$ShortcutPath)
  try {
    $parent = Split-Path -Parent $ShortcutPath
    if (-not (Test-Path -LiteralPath $parent)) { return $false }
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($ShortcutPath)
    $shortcut.TargetPath = $activeExePath
    $shortcut.WorkingDirectory = $activeAppDir
    $shortcut.IconLocation = "$activeExePath,0"
    $shortcut.Description = 'Launch Pixel Desktop Companion directly'
    $shortcut.Save()
    try { Unblock-File -LiteralPath $ShortcutPath -ErrorAction SilentlyContinue } catch {}
    & icacls $ShortcutPath /setintegritylevel Medium /Q 2>$null | Out-Null
    return $true
  } catch {
    return $false
  }
}

$shortcutsCreated = New-Object System.Collections.Generic.List[string]
$repoShortcut = Join-Path $repoRoot 'Pixel.lnk'
if (Set-PixelShortcut -ShortcutPath $repoShortcut) {
  $shortcutsCreated.Add($repoShortcut)
}

foreach ($desktopCandidate in @(
  [Environment]::GetFolderPath('Desktop'),
  (Join-Path $env:USERPROFILE 'OneDrive\Desktop'),
  (Join-Path $env:USERPROFILE 'Desktop')
) | Where-Object { $_ } | Select-Object -Unique) {
  $lnk = Join-Path $desktopCandidate 'Pixel.lnk'
  if (Set-PixelShortcut -ShortcutPath $lnk) {
    $shortcutsCreated.Add($lnk)
    break
  }
}

$startMenuPrograms = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
if (Test-Path -LiteralPath $startMenuPrograms) {
  $startLnk = Join-Path $startMenuPrograms 'Pixel.lnk'
  if (Set-PixelShortcut -ShortcutPath $startLnk) {
    $shortcutsCreated.Add($startLnk)
  }
}

Write-Host ''
Write-Host "[build:app] READY: $activeExePath" -ForegroundColor Green
foreach ($s in $shortcutsCreated) {
  Write-Host "[build:app] Shortcut updated: $s" -ForegroundColor Cyan
}

if ($Launch) {
  Write-Host '[build:app] Launching Pixel...'
  Start-Process -FilePath $activeExePath -WorkingDirectory $activeAppDir
}
