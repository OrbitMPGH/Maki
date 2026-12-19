<#
.SYNOPSIS
  Uploads prepared server upscale models (*.onnx, manifest.json, LICENSES.txt) to the
  upscale-models-v1 GitHub release, verifying manifest SHA-256 checksums first.
#>
param(
  [Parameter(Mandatory = $true)][string]$Folder,
  [string]$Repo = 'OrbitMPGH/Maki',
  [string]$Tag = 'upscale-models-v1'
)

. (Join-Path $PSScriptRoot "_common.ps1")
Require-Command "gh" "Install the GitHub CLI: https://cli.github.com"

$folderPath = (Resolve-Path $Folder).Path
$assets = @(Get-ChildItem -Path $folderPath -File | Where-Object {
  $_.Extension -eq '.onnx' -or $_.Name -in @('manifest.json', 'LICENSES.txt')
})

foreach ($required in @('manifest.json', 'LICENSES.txt')) {
  if (-not ($assets | Where-Object { $_.Name -eq $required })) {
    throw "$required is missing from $folderPath. Run prepare.py first."
  }
}
if (-not ($assets | Where-Object { $_.Extension -eq '.onnx' })) {
  throw "No .onnx files in $folderPath. Run prepare.py first."
}

$manifest = Get-Content (Join-Path $folderPath 'manifest.json') -Raw | ConvertFrom-Json
foreach ($model in $manifest.models) {
  $file = Join-Path $folderPath $model.file
  if (-not (Test-Path $file)) { throw "manifest.json lists $($model.file) but it is not in the folder." }
  Assert-FileSha256 -Path $file -Expected $model.sha256 -Label $model.file
}

Ensure-GitHubRelease -Tag $Tag -Repo $Repo -Title 'Upscale models v1' `
  -Notes 'Models for the optional server-side Page Enhance. Downloaded by Maki on first use. See LICENSES.txt: the SPAN-S model is CC BY-NC 4.0.'

foreach ($asset in $assets) {
  Write-Host "Uploading $($asset.Name) ($([math]::Round($asset.Length / 1MB, 1)) MB)"
  Invoke-Checked { & gh release upload $Tag $asset.FullName --repo $Repo --clobber } "Upload of $($asset.Name) failed."
}

Write-Host "Done: https://github.com/$Repo/releases/tag/$Tag"
