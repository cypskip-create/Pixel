<#
.SYNOPSIS
  Prepares a self-contained, zero-dependency Windows Python 3.12 embeddable runtime
  under python\runtime\ for packaging directly inside release\win-unpacked\Pixel.exe.

.DESCRIPTION
  Downloads the official python.org 64-bit Windows embeddable package (~11 MB),
  configures its ._pth file so bundled `python\pixel_agent` and `python\pixel_worker`
  packages import cleanly from any working directory, and runs a live NDJSON `ping`
  smoke test against `python\agent_service.py`.
#>
[CmdletBinding()]
param(
  [string]$Version = '3.12.10',
  [switch]$Force
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$runtimeDir = Join-Path $root 'python\runtime'
$pythonExe = Join-Path $runtimeDir 'python.exe'
$versionStamp = Join-Path $runtimeDir '.pixel-python-version'
$cacheDir = Join-Path $root '.cache\python-embed'
$zipName = "python-$Version-embed-amd64.zip"
$zipPath = Join-Path $cacheDir $zipName
$url = "https://www.python.org/ftp/python/$Version/$zipName"

$needsInstall = $Force -or -not (Test-Path -LiteralPath $pythonExe) -or -not (Test-Path -LiteralPath $versionStamp)
if (-not $needsInstall) {
  $existing = (Get-Content -LiteralPath $versionStamp -Raw -ErrorAction SilentlyContinue).Trim()
  if ($existing -ne $Version) { $needsInstall = $true }
}

if ($needsInstall) {
  New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
  if (-not (Test-Path -LiteralPath $zipPath)) {
    Write-Host "Downloading official Python $Version embeddable runtime ($url)..." -ForegroundColor Cyan
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing
  }

  if (Test-Path -LiteralPath $runtimeDir) {
    Remove-Item -LiteralPath $runtimeDir -Recurse -Force
  }
  New-Item -ItemType Directory -Force -Path $runtimeDir | Out-Null
  Expand-Archive -LiteralPath $zipPath -DestinationPath $runtimeDir -Force

  # Configure python312._pth so bundled resources/python and repo python/ import cleanly.
  $pthFile = Get-ChildItem -LiteralPath $runtimeDir -Filter 'python*._pth' | Select-Object -First 1
  if ($pthFile) {
    $lines = Get-Content -LiteralPath $pthFile.FullName
    $updated = New-Object System.Collections.Generic.List[string]
    foreach ($line in $lines) {
      if ($line -match '^#\s*import site') {
        $updated.Add('import site')
      } else {
        $updated.Add($line)
      }
    }
    if (-not ($updated -contains '..')) { $updated.Add('..') }
    if (-not ($updated -contains '..\python')) { $updated.Add('..\python') }
    Set-Content -LiteralPath $pthFile.FullName -Value $updated -Encoding ascii
  }

  Set-Content -LiteralPath $versionStamp -Value $Version -Encoding ascii
  Write-Host "Prepared bundled Python $Version runtime at $runtimeDir" -ForegroundColor Green
} else {
  Write-Host "Using cached bundled Python $Version runtime at $runtimeDir" -ForegroundColor DarkGray
}

# Ensure optional voice-runtime directory exists so electron-builder never fails
# when packaging without the heavy local Whisper/Kokoro worker pre-built.
$voiceDistDir = Join-Path $root 'python\dist\PixelVoiceWorker'
if (-not (Test-Path -LiteralPath $voiceDistDir)) {
  New-Item -ItemType Directory -Force -Path $voiceDistDir | Out-Null
}

# Smoke-test the bundled runtime directly against agent_service.py from an unrelated working directory.
$agentScript = Join-Path $root 'python\agent_service.py'
if (-not (Test-Path -LiteralPath $agentScript)) {
  throw "Missing Python agent entrypoint: $agentScript"
}

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $pythonExe
$psi.Arguments = "-u `"$agentScript`""
$psi.WorkingDirectory = $env:TEMP
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.CreateNoWindow = $true
$psi.EnvironmentVariables['PYTHONUTF8'] = '1'
$psi.EnvironmentVariables['PYTHONPATH'] = (Join-Path $root 'python')

$proc = [System.Diagnostics.Process]::Start($psi)
try {
  $proc.StandardInput.WriteLine('{"id":"smoke_1","method":"ping","params":{}}')
  $proc.StandardInput.WriteLine('{"id":"smoke_2","method":"shutdown","params":{}}')
  $proc.StandardInput.Close()
  $stdout = $proc.StandardOutput.ReadToEnd()
  $stderr = $proc.StandardError.ReadToEnd()
  if (-not $proc.WaitForExit(10000)) {
    $proc.Kill()
    throw "Bundled Python agent smoke test timed out. stderr=$stderr"
  }
  $lines = @($stdout -split "`r?`n" | Where-Object { $_.Trim().Length -gt 0 })
  if ($lines.Count -lt 1) {
    throw "Bundled Python agent produced no protocol output. stderr=$stderr"
  }
  $ping = $lines[0] | ConvertFrom-Json
  if ($ping.ok -ne $true -or $ping.result.protocol -ne 'pixel-agent-v2') {
    throw "Bundled Python agent ping returned unexpected payload: $($lines[0])"
  }
  Write-Host "Bundled Python runtime smoke passed: Python $($ping.result.python), protocol=$($ping.result.protocol)" -ForegroundColor Green
} finally {
  if (-not $proc.HasExited) { $proc.Kill() }
  $proc.Dispose()
}
