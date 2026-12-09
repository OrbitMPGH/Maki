<#
.SYNOPSIS
  Downloads the pinned 7-Zip release (pins.env), checks its SHA-256 and extracts 7z.exe, 7z.dll and
  License.txt using Windows' built-in tar (libarchive). The Windows twin of fetch.sh.

.PARAMETER Rid
  win-x64 (default).

.PARAMETER Destination
  Defaults to .artifacts/7zip/<rid>, which the Maki.Api build copies to 7zip/.
#>
[CmdletBinding()]
param(
  [string]$Rid = "win-x64",
  [string]$Destination
)

$ErrorActionPreference = "Stop"
$pins = @{}
foreach ($line in Get-Content (Join-Path $PSScriptRoot "pins.env")) {
  if ($line -match '^\s*([A-Z0-9_]+)=(.*)$') { $pins[$Matches[1]] = $Matches[2].Trim('"') }
}

if ($Rid -ne "win-x64") { throw "7-Zip fetch.ps1 supports win-x64, not $Rid" }

$version = $pins["SEVENZIP_VERSION"]
$url = $pins["SEVENZIP_WIN_X64_URL"]
$sha = $pins["SEVENZIP_WIN_X64_SHA256"]
$files = $pins["SEVENZIP_WIN_X64_FILES"] -split '\s+' | Where-Object { $_ }

$defaultDestination = Join-Path $PSScriptRoot "../../.artifacts/7zip/$Rid"
if (-not $Destination) { $Destination = $defaultDestination }
$Destination = [IO.Path]::GetFullPath($Destination)

function Test-Complete([string]$Folder) {
  foreach ($file in $files) {
    if (-not (Test-Path -LiteralPath (Join-Path $Folder $file) -PathType Leaf)) { return $false }
  }
  if (-not (Test-Path -LiteralPath (Join-Path $Folder "LGPL-2.1.txt") -PathType Leaf)) { return $false }
  return $true
}

$stamp = if ($Destination -eq [IO.Path]::GetFullPath($defaultDestination)) { "$Destination.stamp" } else { $null }
if ($stamp -and (Test-Path $stamp) -and (Get-Content $stamp -Raw).Trim() -eq "$sha $($files -join " ")" -and (Test-Complete $Destination)) {
  Write-Host "7-Zip $version for $Rid is already in $Destination"
  return
}

$work = Join-Path ([IO.Path]::GetTempPath()) "maki-7zip-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
$parent = Split-Path $Destination -Parent
New-Item -ItemType Directory -Force $parent | Out-Null
$stage = Join-Path $parent ".7zip-stage-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $stage | Out-Null
try {
  $installer = Join-Path $work "7z-x64.exe"
  Write-Host "Downloading 7-Zip $version for $Rid"
  $ProgressPreference = "SilentlyContinue"
  Invoke-WebRequest $url -OutFile $installer -UseBasicParsing
  $actual = (Get-FileHash $installer -Algorithm SHA256).Hash.ToLowerInvariant()
  if ($actual -ne $sha) { throw "SHA-256 mismatch for $url (expected $sha, got $actual)" }

  & tar.exe -xf $installer -C $stage @files
  if ($LASTEXITCODE -ne 0) { throw "tar.exe failed to extract 7-Zip files (exit $LASTEXITCODE)" }
  Copy-Item (Join-Path $PSScriptRoot "LGPL-2.1.txt") (Join-Path $stage "LGPL-2.1.txt")
  if (-not (Test-Complete $stage)) { throw "The installer did not give every file in $($files -join ' ')" }

  if ($stamp -and (Test-Path $stamp)) { Remove-Item $stamp -Force }
  if (Test-Path $Destination) { Remove-Item $Destination -Recurse -Force }
  Move-Item $stage $Destination
  if ($stamp) { Set-Content $stamp "$sha $($files -join ' ')" -NoNewline }
  $size = (Get-ChildItem $Destination -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
  Write-Host ("7-Zip $version for $Rid is in $Destination ({0:N1} MB)" -f $size)
} finally {
  Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
  if (Test-Path $stage) { Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue }
}
