<#
.SYNOPSIS
  Build and push an official multi-arch Maki release image via docker buildx (amd64 + arm64),
  mirroring .github/workflows/docker.yml tag rules (<version>, <major>.<minor>, <major>, latest).
.NOTES
  Requires a clean tree and an existing git tag v<Version> at HEAD unless overridden with
  -AllowDirty / -SkipTagCheck. -NoPush requires -Amd64Only (buildx cannot --load multi-arch).
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)]
  [string]$Version,
  [string]$Registry = "ghcr.io/orbitmpgh/maki",
  [switch]$Amd64Only,
  [switch]$NoPush,
  [switch]$AllowDirty,
  [switch]$SkipTagCheck
)

. (Join-Path $PSScriptRoot "_common.ps1")
$null = Initialize-RepoRoot

if ($Registry -cne $Registry.ToLowerInvariant()) {
  throw "Registry must be lowercase for ghcr: $Registry"
}

$version = $Version -replace '^v', ''
if ($version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
  throw "Version must be X.Y.Z or X.Y.Z-<prerelease> (got '$Version')"
}
$stable = $version -notmatch '-'

if ($NoPush -and -not $Amd64Only) {
  throw "-NoPush needs -Amd64Only - buildx can't --load a multi-platform build, only --push it"
}
if (-not $AllowDirty -and (git status --porcelain)) {
  throw "Working tree is dirty. An official release image should build from a clean, tagged commit - commit/stash first, or pass -AllowDirty for a throwaway test build."
}

$tagRef = "v$version"
if (-not $SkipTagCheck) {
  $tagCommit = git rev-parse --verify --quiet "$tagRef^{commit}" 2>$null
  $headCommit = git rev-parse HEAD
  if (-not $tagCommit) {
    throw "Git tag '$tagRef' doesn't exist. Create and push it first:`n  git tag $tagRef && git push origin $tagRef`nor pass -SkipTagCheck for a build that isn't a real release."
  }
  if ($tagCommit.Trim() -ne $headCommit.Trim()) {
    throw "Git tag '$tagRef' doesn't point at HEAD ($($tagCommit.Substring(0,7)) vs $($headCommit.Substring(0,7))). Check out the tagged commit, or pass -SkipTagCheck."
  }
}

$full = (git rev-parse HEAD).Trim()
$platforms = if ($Amd64Only) { "linux/amd64" } else { "linux/amd64,linux/arm64" }

$tags = @("${Registry}:$version")
if ($stable) {
  $parts = $version.Split('.')
  $tags += "${Registry}:$($parts[0]).$($parts[1])", "${Registry}:$($parts[0])", "${Registry}:latest"
}

Write-Step "Building $($tags -join ', ')"
Write-Step "Platforms: $platforms"

# Use `buildx ls` rather than `buildx inspect` so stderr under ErrorActionPreference=Stop doesn't abort.
$builderName = "maki-release"
if (docker buildx ls | Select-String -Pattern "^$builderName\b") {
  docker buildx use $builderName | Out-Null
} else {
  docker buildx create --name $builderName --driver docker-container --use | Out-Null
}

$tagArgs = $tags | ForEach-Object { "-t", $_ }
$pushOrLoad = if ($NoPush) { "--load" } else { "--push" }
Invoke-Checked {
  docker buildx build --platform $platforms -f distribution/docker/Dockerfile `
    --build-arg VERSION=$version --build-arg SOURCE_COMMIT=$full @tagArgs $pushOrLoad .
} "docker buildx build failed. If it's an arm64 'exec format error', binfmt/qemu isn't registered - run: docker run --privileged --rm tonistiigi/binfmt --install all"

$verb = if ($NoPush) { "Built (not pushed)" } else { "Pushed" }
Write-Host "${verb}: $($tags -join ', ')" -ForegroundColor Green
