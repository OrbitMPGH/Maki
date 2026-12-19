<#
.SYNOPSIS
  Exports, validates and (optionally) publishes crowd-graph and behavioural artifacts for Maki's
  recommendation engine. Stops after packing unless -Publish is given.
.NOTES
  coread-graph.db holds per-user rows and must NEVER leave the machine; only exported aggregates
  ship. graph-artifact.cs and the installers also refuse any per-user tables or fold-limited builds.
#>
[CmdletBinding()]
param(
  [ValidateSet("reco", "coread", "taste", "feel", "cohorts", "ease", "pageshare", "pagesharefeel", "both", "all")]
  [string]$Graph = "both",
  [string]$ArtifactsDir = "",
  [long]$MinPairs = 0,
  [switch]$SkipExport,
  [switch]$Publish
)

. (Join-Path $PSScriptRoot "_common.ps1")
$repoRoot = Initialize-RepoRoot
if (-not $ArtifactsDir) { $ArtifactsDir = Join-Path $repoRoot ".artifacts" }

$stableUrlNote = " Assets on this tag are replaced in place, so the download URL is stable."
function New-Profile {
  param(
    [string]$Name, [string]$Label, [string]$Tag, [string]$Fetcher, [string]$ExportDb,
    [long]$MinPairs, [string]$Notes, [string]$WorkingDb = "coread-graph.db",
    [string]$WorkingArg = "--work", [string]$OutArg = "--out",
    [switch]$IsBuild, [switch]$IsPython, [switch]$PackOnly, [System.Collections.IDictionary]$ExtraArgs = @{}
  )
  [pscustomobject]@{
    Name = $Name; Label = $Label; Tag = $Tag; Fetcher = $Fetcher; ExportDb = $ExportDb
    WorkingDb = $WorkingDb; WorkingArg = $WorkingArg; OutArg = $OutArg; MinPairs = $MinPairs
    IsBuild = [bool]$IsBuild; IsPython = [bool]$IsPython; PackOnly = [bool]$PackOnly
    ExtraArgs = $ExtraArgs; Notes = $Notes + $stableUrlNote
  }
}

# Tags must match the ReleaseTag constants on the corresponding installers.
$profiles = @{
  reco = New-Profile "reco" "Co-recommendation graph" "reco-graph-latest" "fetch-reco-graph.cs" "reco-edges.db" 20000 `
    -WorkingDb "reco-graph.db" -WorkingArg "--graph" `
    -Notes "Aggregated 'readers also liked' pairs from AniList and MyAnimeList, keyed by MangaBaka id, for Maki's recommendation engine. Derived from public recommendation submissions; contains no user data."
  coread = New-Profile "coread" "Co-read graph" "coread-graph-latest" "fetch-coread-graph.cs" "coread-edges.db" 100000 `
    -Notes "Co-occurrence across AniList reading lists, keyed by MangaBaka id, for Maki's recommendation engine. An aggregate only: no per-user row is included, and the tooling refuses to publish a file that carries one."
  taste = New-Profile "taste" "Behavioural vectors" "taste-vectors-latest" "build-taste-vectors.cs" "taste-vectors.db" 20000 -IsBuild `
    -Notes "Item vectors factorized from AniList reading lists, keyed by MangaBaka id, for Maki's recommendation engine. An aggregate only: no per-user row is included, the tooling refuses to publish a file that carries one, and it also refuses a fold-limited evaluation build."
  feel = New-Profile "feel" "Feel vectors" "feel-vectors-latest" "build-feel-vectors.py" "feel-vectors.db" 20000 `
    -WorkingDb "coread-edges.db" -WorkingArg "--coread" -IsBuild -IsPython `
    -ExtraArgs ([ordered]@{ "--dump" = "mangabaka.full.db"; "--embeddings" = "embeddings-base.db"; "--reco" = "reco-edges.db" }) `
    -Notes "Recommendation-only contrastive feel vectors trained from public catalogue metadata (text embeddings, tags, genres, type, year, publishers) aligned against co-read and vote pairs, keyed by MangaBaka id, for Maki's More like this rail. An aggregate only: no per-user row is included, and the tooling refuses any fold-limited evaluation build."
  ease = New-Profile "ease" "Also-finished table" "ease-table-latest" "build-ease-table.py" "ease-table.db" 1000000 `
    -IsBuild -IsPython -ExtraArgs ([ordered]@{ "--dump" = "mangabaka.full.db" }) `
    -Notes "Item-item weights fitted (EASE) on AniList reading lists: how much finishing one series predicts finishing another, keyed by MangaBaka id, for Maki's personal recommendations. An aggregate only: no per-user row is included, the tooling refuses to publish a file that carries one, and it also refuses a fold-limited evaluation build."
  pageshare = New-Profile "pageshare" "Page-share table" "page-share-latest" "build-page-share.py" "page-share.db" 1000 `
    -WorkingDb "" -PackOnly `
    -Notes "How often each series lands on a reader's Recommended page, measured over the engine's own pages for AniList reading lists, keyed by MangaBaka id, for the page-share penalty in Maki's personal recommendations. An aggregate only: one share per series, no per-user row, and the tooling refuses a fold-limited evaluation build."
  pagesharefeel = New-Profile "pagesharefeel" "Page-share table (feel vectors)" "page-share-feel-latest" "build-page-share.py" "page-share-feel.db" 1000 `
    -WorkingDb "" -PackOnly `
    -Notes "How often each series lands on a reader's Recommended page, measured over the feel-vector engine's own pages for AniList reading lists, keyed by MangaBaka id, for the page-share penalty in Maki's personal recommendations when feel vectors are on. An aggregate only: one share per series, no per-user row, and the tooling refuses a fold-limited evaluation build."
  cohorts = New-Profile "cohorts" "Reader cohorts" "reader-cohorts-latest" "build-reader-cohorts.cs" "reader-cohorts.db" 20000 `
    -IsBuild -ExtraArgs ([ordered]@{ "--dump" = "mangabaka.full.db"; "--taste" = "taste-vectors.db" }) `
    -Notes "What groups of AniList readers finished and scored, keyed by MangaBaka id, for Maki's 'readers like you' surfaces. An aggregate only, and one with no user axis at all: every row describes a group or a series, cohort membership is never written down, the tooling refuses to publish a file carrying a per-user table, and it also refuses a fold-limited evaluation build."
}

$selected = switch ($Graph) {
  "both" { @($profiles.reco, $profiles.coread) }
  "all"  { @($profiles.reco, $profiles.coread, $profiles.taste, $profiles.feel, $profiles.cohorts, $profiles.ease) }
  default { @($profiles[$Graph]) }
}

Require-Command "dotnet" "Install the .NET SDK (the export/pack tools are file-based C# apps)."
if (-not $SkipExport -and ($selected | Where-Object { $_.IsPython })) {
  Require-Command "python" "build-ease-table.py needs Python with numpy and scipy."
}
if ($Publish) { Require-Command "gh" "Install the GitHub CLI: https://cli.github.com" }

New-Item -ItemType Directory -Path $ArtifactsDir -Force | Out-Null
$repoSlug = Get-GitHubRepoSlug -Publish:$Publish
$packTool = Join-Path $PSScriptRoot "graph-artifact.cs"

Write-Host "artifacts dir : $ArtifactsDir"
Write-Host "graphs        : $(($selected | ForEach-Object { $_.Name }) -join ', ')`n"

$built = @()
foreach ($g in $selected) {
  Write-Step "===== $($g.Name) -> tag '$($g.Tag)' ====="

  $workDb = Join-Path $ArtifactsDir $g.WorkingDb
  $edgesDb = Join-Path $ArtifactsDir $g.ExportDb
  $outDir = Join-Path $ArtifactsDir "out\$($g.Name)"
  $floor = if ($MinPairs -gt 0) { $MinPairs } else { $g.MinPairs }

  if ($g.PackOnly) {
    if (-not (Test-Path $edgesDb)) { throw "No $edgesDb. Build it with $($g.Fetcher) first (see its header)." }
    Write-Step "Packing $edgesDb as it stands."
  } elseif ($SkipExport) {
    if (-not (Test-Path $edgesDb)) { throw "-SkipExport was given but $edgesDb does not exist." }
    Write-Step "Skipping export; packing $edgesDb as it stands."
  } else {
    if (-not (Test-Path $workDb)) {
      $hint = if ($g.IsBuild) { "fetch-coread-graph.cs" } else { $g.Fetcher }
      throw "No $workDb. Run: dotnet run distribution/$hint -- fetch"
    }
    $fetcher = Join-Path $PSScriptRoot $g.Fetcher
    if ($g.IsBuild) {
      $extra = @()
      foreach ($flag in $g.ExtraArgs.Keys) { $extra += $flag, (Join-Path $ArtifactsDir $g.ExtraArgs[$flag]) }
      $cmd = if ($g.IsPython) { { & python $fetcher $g.WorkingArg $workDb $g.OutArg $edgesDb @extra } }
             else             { { & dotnet run $fetcher -- $g.WorkingArg $workDb $g.OutArg $edgesDb @extra } }
    } else {
      $cmd = { & dotnet run $fetcher -- export $g.WorkingArg $workDb --out-db $edgesDb }
    }
    Invoke-Checked -Native $cmd "Exporting the $($g.Name) graph failed - nothing packed."
  }

  Reset-Directory $outDir
  Invoke-Checked -Native { & dotnet run $packTool -- $g.Name $edgesDb $outDir $floor } `
    "Validating/packing the $($g.Name) graph failed - nothing packed."

  $packed = Update-ArtifactManifest -OutDir $outDir -RepoSlug $repoSlug -Tag $g.Tag
  $m = $packed.Manifest
  $props = $m.PSObject.Properties.Name
  $counts = if ($props -contains "pairCount") { "$($m.pairCount) pairs over $($m.seriesCount) series" }
    elseif ($props -contains "weightCount") { "$($m.weightCount) weights over $($m.itemCount) seeds, $($m.trainedReaders) readers" }
    elseif ($props -contains "rowCount") { "$($m.rowCount) series from $($m.readers) pages" }
    elseif ($props -contains "cohortItemCount") { "$($m.cohortItemCount) cohort rows over $($m.itemCount) series, $($m.cohortCount) cohorts" }
    else { "$($m.itemCount) vectors at $($m.dimensions) dims" }

  Write-Host "`n  artifact : $($packed.ArchivePath) ($([math]::Round((Get-Item $packed.ArchivePath).Length / 1MB, 1)) MB)"
  Write-Host "  counts   : $counts"
  Write-Host "  sha256   : $($m.sha256)`n"

  $built += [pscustomobject]@{
    Name = $g.Name; Tag = $g.Tag; Title = $g.Label; Notes = $g.Notes
    ArchivePath = $packed.ArchivePath; ManifestPath = $packed.ManifestPath; FileName = $packed.FileName
  }
}

Publish-ArtifactReleases -Items $built -RepoSlug $repoSlug -ArtifactsDir $ArtifactsDir -Publish:$Publish
