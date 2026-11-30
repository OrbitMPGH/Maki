<#
.SYNOPSIS
  Downloads the pinned OpenVINO wheel (pins.env), checks its SHA-256 and keeps only the libraries
  the server upscaler loads, plus their licences. The Windows twin of fetch.sh.

.PARAMETER Rid
  win-x64 (default) or linux-x64.

.PARAMETER Destination
  Defaults to .artifacts/openvino/<rid>, which the Maki.Api build copies to openvino/.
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

$key = switch ($Rid) {
  "win-x64" { "WIN_X64" }
  "linux-x64" { "LINUX_X64" }
  default { throw "OpenVINO is not shipped for $Rid" }
}
$version = $pins["OPENVINO_VERSION"]
$url = $pins["OPENVINO_${key}_URL"]
$sha = $pins["OPENVINO_${key}_SHA256"]
$files = $pins["OPENVINO_${key}_FILES"] -split '\s+' | Where-Object { $_ }

$defaultDestination = Join-Path $PSScriptRoot "../../.artifacts/openvino/$Rid"
if (-not $Destination) { $Destination = $defaultDestination }
$Destination = [IO.Path]::GetFullPath($Destination)

# Every library and the licence must be in a folder for it to count as fetched.
function Test-Complete([string]$Folder) {
  if (-not (Test-Path -LiteralPath (Join-Path $Folder "licenses/LICENSE") -PathType Leaf)) { return $false }
  foreach ($file in $files) {
    if (-not (Test-Path -LiteralPath (Join-Path $Folder $file) -PathType Leaf)) { return $false }
  }
  return $true
}

$stamp = if ($Destination -eq [IO.Path]::GetFullPath($defaultDestination)) { "$Destination.stamp" } else { $null }
if ($stamp -and (Test-Path $stamp) -and (Get-Content $stamp -Raw).Trim() -eq "$sha $($files -join " ")" -and (Test-Complete $Destination)) {
  Write-Host "OpenVINO $version for $Rid is already in $Destination"
  return
}

$work = Join-Path ([IO.Path]::GetTempPath()) "maki-openvino-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $work | Out-Null
# Staged beside the destination, checked, then swapped in, so a failed fetch never leaves a partial folder.
$parent = Split-Path $Destination -Parent
New-Item -ItemType Directory -Force $parent | Out-Null
$stage = Join-Path $parent ".openvino-stage-$([guid]::NewGuid().ToString('N'))"
try {
  $wheel = Join-Path $work "openvino.whl"
  Write-Host "Downloading OpenVINO $version for $Rid"
  $ProgressPreference = "SilentlyContinue"
  Invoke-WebRequest $url -OutFile $wheel -UseBasicParsing
  $actual = (Get-FileHash $wheel -Algorithm SHA256).Hash.ToLowerInvariant()
  if ($actual -ne $sha) { throw "SHA-256 mismatch for $url (expected $sha, got $actual)" }

  $licenses = New-Item -ItemType Directory -Force (Join-Path $stage "licenses")
  $info = "openvino-$version.dist-info/licenses/"
  Add-Type -AssemblyName System.IO.Compression.FileSystem
  $zip = [IO.Compression.ZipFile]::OpenRead($wheel)
  try {
    foreach ($file in $files) {
      $entry = $zip.GetEntry("openvino/libs/$file")
      if (-not $entry) { throw "openvino/libs/$file is not in the wheel" }
      [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $stage $file))
    }
    foreach ($entry in $zip.Entries | Where-Object { $_.FullName.StartsWith($info) -and $_.Name }) {
      [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $licenses $entry.Name))
    }
  } finally { $zip.Dispose() }
  if (-not (Test-Complete $stage)) { throw "The wheel did not give every file in $($files -join " ")" }

  if ($stamp -and (Test-Path $stamp)) { Remove-Item $stamp -Force }
  if (Test-Path $Destination) { Remove-Item $Destination -Recurse -Force }
  Move-Item $stage $Destination
  if ($stamp) { Set-Content $stamp "$sha $($files -join " ")" -NoNewline }
  $size = (Get-ChildItem $Destination -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
  Write-Host ("OpenVINO $version for $Rid is in $Destination ({0:N1} MB)" -f $size)
} finally {
  Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
  if (Test-Path $stage) { Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue }
}
