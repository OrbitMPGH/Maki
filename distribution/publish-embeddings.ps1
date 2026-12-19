<#
.SYNOPSIS
  Builds (or incrementally refreshes) the base embedding index in .artifacts and optionally
  uploads it to its GitHub release tag. Stops after packing unless -Publish is given.
.DESCRIPTION
  -Cuda builds against Microsoft.ML.OnnxRuntime.Gpu (needs CUDA 13.x + cuDNN 9.x) and defaults
  -Precision to fp32 so the pass stays on GPU, then restores Maki.Metadata back to CPU ONNX.
  -CheckGpu resolves and prints the GPU libraries and exits without building.
#>
[CmdletBinding()]
param(
  [string]$ArtifactsDir = "",
  [int]$MinRows = 50000,
  [switch]$Publish,
  [switch]$Cuda,
  [switch]$CheckGpu,
  [ValidateSet("", "int8", "fp32")]
  [string]$Precision = ""
)

. (Join-Path $PSScriptRoot "_common.ps1")
. (Join-Path $PSScriptRoot "gpu-libraries.ps1")
$repoRoot = Initialize-RepoRoot
if (-not $ArtifactsDir) { $ArtifactsDir = Join-Path $repoRoot ".artifacts" }

# Read the base model contract from source so the artifact matches what the client polls.
function Get-ModelProfile {
  $path = Join-Path $repoRoot "src\Maki.Metadata\Embedding\EmbeddingModelProfile.cs"
  $text = Get-Content $path -Raw
  if ($text -notmatch '(?s)EmbeddingModelProfile\s+Base\s*=\s*new\((.*?PrebuiltTag:\s*"[^"]+")') {
    throw "Could not find the 'Base' model profile in $path"
  }
  $block = $Matches[1]
  if ($block -notmatch 'Dimensions:\s*(\d+)') { throw "Could not read Dimensions for 'Base'" }
  $dims = [int]$Matches[1]
  if ($block -notmatch 'Version:\s*"([^"]+)"') { throw "Could not read Version for 'Base'" }
  $version = $Matches[1]
  if ($block -notmatch 'PrebuiltTag:\s*"([^"]+)"') { throw "Could not read PrebuiltTag for 'Base'" }
  return [pscustomobject]@{ Model = "base"; Dimensions = $dims; Version = $version; Tag = $Matches[1] }
}

Require-Command "dotnet" "Install the .NET SDK (the build/pack tools are file-based C# apps)."
if ($Publish) { Require-Command "gh" "Install the GitHub CLI: https://cli.github.com" }
New-Item -ItemType Directory -Path $ArtifactsDir -Force | Out-Null

if ($Cuda) {
  Write-Host "GPU libraries:"
  Initialize-GpuLibraryPath
  $env:MAKI_EMBED_PROVIDER = "cuda"
  if (-not $Precision) { $Precision = "fp32" }
} else {
  $env:MAKI_EMBED_PROVIDER = $null
}
# MakiOnnxGpu must be passed via -p:, never env, so NuGet's restore no-op check sees it.
$env:MakiOnnxGpu = $null
$env:MAKI_EMBED_PRECISION = if ($Precision) { $Precision } else { $null }

if ($CheckGpu) {
  if (-not $Cuda) { throw "-CheckGpu only means anything with -Cuda." }
  Write-Host "`nGPU libraries resolved. Re-run without -CheckGpu to build." -ForegroundColor Green
  exit 0
}

$effectivePrecision = if ($Precision) { $Precision } else { "int8" }
$runtime = if ($Cuda) { "CUDA, $effectivePrecision" } else { "CPU, $effectivePrecision" }
Write-Host "artifacts dir : $ArtifactsDir"
Write-Host "runtime       : $runtime`n"
if ($Cuda) {
  Write-Warning "Building against Microsoft.ML.OnnxRuntime.Gpu. This is a large restore and needs CUDA 13.x + cuDNN 9.x present. If it is not, the pass finishes on the CPU and only logs a warning."
}

$buildTool = Join-Path $PSScriptRoot "build-embeddings.cs"
$packTool = Join-Path $PSScriptRoot "embeddings-artifact.cs"
$repoSlug = Get-GitHubRepoSlug -Publish:$Publish

$m = "base"
$info = Get-ModelProfile
Write-Step "===== $m ($($info.Version), $($info.Dimensions) dims -> tag '$($info.Tag)') ====="

$buildArgs = @($buildTool)
if ($Cuda) { $buildArgs += "-p:MakiOnnxGpu=true" }
$buildArgs += @("--", $m, $ArtifactsDir)
$buildExit = Invoke-Native { & dotnet run @buildArgs }
if ($Cuda) { Restore-CpuOnnxRuntime }
if ($buildExit -ne 0) { throw "Building the $m index failed - nothing packed." }

$indexDb = Join-Path $ArtifactsDir "embeddings-$m.db"
$outDir = Join-Path $ArtifactsDir "out\$m"
Reset-Directory $outDir
# --no-cache avoids stale %TEMP%\dotnet\runfile caches missing cleaned dependency DLLs.
Invoke-Checked -Native { & dotnet run --no-cache $packTool -- $indexDb $outDir $info.Dimensions $MinRows } `
  "Validating/packing the $m index failed - nothing packed."

$packed = Update-ArtifactManifest -OutDir $outDir -RepoSlug $repoSlug -Tag $info.Tag -Extra @{
  modelVersion = $info.Version; modelPrecision = $effectivePrecision
}

Write-Host "`n  artifact : $($packed.ArchivePath) ($([math]::Round((Get-Item $packed.ArchivePath).Length / 1MB)) MB)"
Write-Host "  vectors  : $($packed.Manifest.rowCount) rows, $($packed.Manifest.vocabRowCount) tag vocabulary entries"
Write-Host "  sha256   : $($packed.Manifest.sha256)`n"

$built = @([pscustomobject]@{
  Name = $m; Tag = $info.Tag; Title = "Prebuilt embedding index ($m)"
  Notes = "Prebuilt $m embedding index for Maki's Discover search and recommendations. Generated from the public MangaBaka dump; contains no user data. Assets on this tag are replaced in place, so the download URL is stable."
  ArchivePath = $packed.ArchivePath; ManifestPath = $packed.ManifestPath; FileName = $packed.FileName
})
Publish-ArtifactReleases -Items $built -RepoSlug $repoSlug -ArtifactsDir $ArtifactsDir -Publish:$Publish
