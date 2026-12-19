<#
.SYNOPSIS
  Build and push a single-arch (amd64) nightly Maki Docker image locally, stamped with
  <NextVersion>-nightly.<stamp>-<sha> (defaults to patch-bumping the latest merged v* tag).
#>
[CmdletBinding()]
param(
  [string]$Tag = "nightly",
  [string]$Registry = "ghcr.io/orbitmpgh/maki",
  [string]$NextVersion,
  [switch]$NoPush,
  [switch]$SkipDeploy
)

. (Join-Path $PSScriptRoot "_common.ps1")
$null = Initialize-RepoRoot

$sha   = (git rev-parse --short HEAD).Trim()
$full  = (git rev-parse HEAD).Trim()
$dirty = if (git status --porcelain) { "-dirty" } else { "" }
$stamp = Get-Date -Format "yyyyMMddHHmm"

# SemVer prereleases sort before their release, so default to patch-bumping the latest merged v* tag.
if ($NextVersion) {
  $target = $NextVersion -replace '^v', ''
  if ($target -notmatch '^\d+\.\d+\.\d+$') { throw "NextVersion must be X.Y.Z (got '$NextVersion')" }
} else {
  $base = git tag --merged HEAD --sort=-v:refname --list 'v*' | Select-Object -First 1
  if ($base) {
    $p = (($base -replace '^v', '') -replace '-.*$', '').Split('.')
    $target = "$($p[0]).$($p[1]).$([int]$p[2] + 1)"
  } else {
    $target = "0.0.0"
  }
}
$version = "$target-nightly.$stamp-$sha$dirty"

Write-Step "Building ${Registry}:$Tag  (version $version)"
Invoke-Checked {
  docker build -f distribution/docker/Dockerfile `
    --build-arg VERSION=$version --build-arg SOURCE_COMMIT=$full -t "${Registry}:$Tag" .
} "docker build failed"

if ($NoPush) {
  Write-Host "Built (not pushed): ${Registry}:$Tag" -ForegroundColor Green
  return
}

Invoke-Checked { docker push "${Registry}:$Tag" } "docker push failed (logged in to ghcr?)"
Write-Host "Pushed ${Registry}:$Tag" -ForegroundColor Green

$postPush = Join-Path $PSScriptRoot "local/post-push.ps1"
if ((Test-Path $postPush) -and -not $SkipDeploy) {
  & $postPush -Image "${Registry}:$Tag" -Version $version
} else {
  Write-Step "On Unraid: docker pull ${Registry}:$Tag  then restart the container."
}
