<#
.SYNOPSIS
  Exports, validates and (optionally) publishes the crowd graphs Maki's recommendation engine
  reads, so users get each channel in a download instead of a fetch measured in days.

.DESCRIPTION
  Two artifacts, one script, because everything but the validation is identical and two copies of
  this would be two copies to keep in step.

    reco   - reco-edges.db, aggregated "if you liked X, try Y" submissions from AniList and
             MyAnimeList, keyed by MangaBaka id with vote counts. Identifies nobody: the fetcher
             never stores a per-user row at all.

    coread - coread-edges.db, co-occurrence across AniList reading lists. Derived from per-user
             data, and the export is the only part that may leave this machine. graph-artifact.cs
             refuses outright to pack anything still carrying user_entry, user_state or
             pending_user, before it checks anything else and with no override - see the
             PUBLISHING SAFELY note below.

    ease   - ease-table.db, the EASE item-item weights build-ease-table.py fits on the same reading
             lists (Python, numpy and scipy). Packed with the same per-user refusal, plus a refusal
             of any fold-limited evaluation build.

    pageshare - page-share.db, how often each series lands on a reader's Recommended page.
             Built by hand first (the eval harness writes the pages, build-page-share.py turns
             them into the table; see that script's header), so this kind only packs and publishes
             what is at <ArtifactsDir>\page-share.db. Same two refusals as ease.

    pagesharefeel - page-share-feel.db, the same table built from the feel-vector engine's pages,
             on its own tag (page-share-feel-latest) so installs that predate feel vectors, which poll
             page-share-latest and run the text engine, never take it. Packs
             <ArtifactsDir>\page-share-feel.db.

    ranker - ranker.db, the personal-shelf tree model plus the page-share table built from its own
             pages, in one file (tag ranker-v1-latest). Built by hand first with
             `pack-ranker.cs build` (see its header); this kind validates it with the app's own
             RankerInstaller checks, packs and publishes <ArtifactsDir>\ranker.db.

  Three steps per graph, all inside the git-ignored .artifacts folder:

    1. The fetcher's `export` mode folds its resumable working database into the shippable pair
       table, VACUUMed and indexed, with a meta table describing itself.
    2. graph-artifact.cs validates it and compresses it to .zst with a manifest.json.
    3. Only with -Publish, and only after a y/N gate: create or reuse the release tag and upload
       the artifact + manifest.

  Without -Publish the script stops after step 2 and tells you what it would have uploaded.
  Nothing leaves the machine.

  This does not touch your running Maki install: it works in .artifacts, not your config dir.

.NOTES
  PUBLISHING SAFELY
  coread-graph.db and coread-edges.db differ by four characters and live in the same folder. The
  first holds one row per user per series read; the second is the aggregate that ships. Publishing
  the first would be a privacy incident rather than a broken feature, so it is refused in three
  places: here, by graph-artifact.cs before it packs anything, and by CoReadInstaller before it
  installs anything. If any of them says a file holds per-user reading tables, do not work around
  it - re-run the export.

.PARAMETER Graph
  Which graph to work on: reco, coread, or both (the default).

.PARAMETER ArtifactsDir
  Where the working graphs, exports and packed artifacts live. Defaults to .artifacts in the repo
  root (git-ignored).

.PARAMETER MinPairs
  Refuse to publish fewer than this many pairs. Guards against shipping a fetch that is still
  running: a partial graph is not wrong, but it is worse than the one already published. Applied
  per graph, so it defaults per graph unless given explicitly.

.PARAMETER SkipExport
  Pack the existing export as it already stands instead of re-folding it from the working database.
  Use it when the export came from somewhere else.

.PARAMETER Publish
  Actually upload. Without it the script is a dry run.

.EXAMPLE
  ./distribution/publish-graph.ps1
  Export, validate and pack both graphs. Prints what would be uploaded. Uploads nothing.

.EXAMPLE
  ./distribution/publish-graph.ps1 -Graph coread -Publish
  Just the co-read graph, uploaded after confirmation.
#>
[CmdletBinding()]
param(
  [ValidateSet("reco", "coread", "taste", "feel", "cohorts", "ease", "pageshare", "pagesharefeel", "ranker", "searchprofiles", "both", "all")]
  [string]$Graph = "both",
  [string]$ArtifactsDir = "",
  [long]$MinPairs = 0,
  [switch]$SkipExport,
  [switch]$Publish
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
Set-Location $repoRoot
if (-not $ArtifactsDir) { $ArtifactsDir = Join-Path $repoRoot ".artifacts" }

# Everything that differs between the two graphs, in one place. The tags must match the ReleaseTag
# constants on RecoGraphInstaller and CoReadInstaller, which is what clients poll.
$profiles = @{
  reco = [pscustomobject]@{
    Name       = "reco"
    Label      = "Co-recommendation graph"
    Tag        = "reco-graph-latest"
    Fetcher    = "fetch-reco-graph.cs"
    WorkingDb  = "reco-graph.db"
    ExportDb   = "reco-edges.db"
    WorkingArg = "--graph"
    MinPairs   = 20000
    Notes      = "Aggregated 'readers also liked' pairs from AniList and MyAnimeList, keyed by MangaBaka id, for Maki's recommendation engine. Derived from public recommendation submissions; contains no user data. Assets on this tag are replaced in place, so the download URL is stable."
  }
  coread = [pscustomobject]@{
    Name       = "coread"
    Label      = "Co-read graph"
    Tag        = "coread-graph-latest"
    Fetcher    = "fetch-coread-graph.cs"
    WorkingDb  = "coread-graph.db"
    ExportDb   = "coread-edges.db"
    WorkingArg = "--work"
    MinPairs   = 100000
    Notes      = "Co-occurrence across AniList reading lists, keyed by MangaBaka id, for Maki's recommendation engine. An aggregate only: no per-user row is included, and the tooling refuses to publish a file that carries one. Assets on this tag are replaced in place, so the download URL is stable."
  }
  taste = [pscustomobject]@{
    Name       = "taste"
    Label      = "Behavioural vectors"
    Tag        = "taste-vectors-latest"
    Fetcher    = "build-taste-vectors.cs"
    WorkingDb  = "coread-graph.db"
    ExportDb   = "taste-vectors.db"
    WorkingArg = "--work"
    OutArg     = "--out"
    IsBuild    = $true
    MinPairs   = 20000
    Notes      = "Item vectors factorized from AniList reading lists, keyed by MangaBaka id, for Maki's recommendation engine. An aggregate only: no per-user row is included, the tooling refuses to publish a file that carries one, and it also refuses a fold-limited evaluation build. Assets on this tag are replaced in place, so the download URL is stable."
  }
  feel = [pscustomobject]@{
    Name         = "feel"
    Label        = "Feel vectors"
    Tag          = "feel-vectors-latest"
    Fetcher      = "build-feel-vectors.py"
    WorkingDb    = "coread-edges.db"
    ExportDb     = "feel-vectors.db"
    WorkingArg   = "--coread"
    OutArg       = "--out"
    IsBuild      = $true
    IsPython     = $true
    DumpDb       = "mangabaka.full.db"
    EmbeddingsDb = "embeddings-base.db"
    RecoDb       = "reco-edges.db"
    MinPairs     = 20000
    Notes        = "Recommendation-only contrastive feel vectors trained from public catalogue metadata (text embeddings, tags, genres, type, year, publishers) aligned against co-read and vote pairs, keyed by MangaBaka id, for Maki's More like this rail. An aggregate only: no per-user row is included, and the tooling refuses any fold-limited evaluation build. Assets on this tag are replaced in place, so the download URL is stable."
  }
  ease = [pscustomobject]@{
    Name       = "ease"
    Label      = "Also-finished table (Wave 2)"
    Tag        = "ease-table-v2-latest"
    Fetcher    = "build-ease-table.py"
    WorkingDb  = "coread-graph.db"
    ExportDb   = "ease-table.db"
    WorkingArg = "--work"
    OutArg     = "--out"
    IsBuild    = $true
    IsPython   = $true
    DumpDb     = "mangabaka.full.db"
    ExtraArgs  = @("--statuses", "COMPLETED,CURRENT=0.5", "--momentum", "0.1", "--factors", "128")
    MinPairs   = 1000000
    Notes      = "Item-item weights fitted (EASE, COMPLETED+CURRENT=0.5, momentum 0.1, formatVersion 2) and a least squares factor model (128 values a title) on AniList reading lists, keyed by MangaBaka id, for Maki Wave 2+ personal recommendations. Separate tag from ease-table-latest so older builds keep the completion-only table. An aggregate only: no per-user row is included, the tooling refuses to publish a file that carries one, and it also refuses a fold-limited evaluation build. Assets on this tag are replaced in place, so the download URL is stable."
  }
  pageshare = [pscustomobject]@{
    Name       = "pageshare"
    Label      = "Page-share table (Wave 2)"
    Tag        = "page-share-v2-latest"
    Fetcher    = "build-page-share.py"
    WorkingDb  = ""
    ExportDb   = "page-share.db"
    PackOnly   = $true
    MinPairs   = 1000
    Notes      = "How often each series lands on a reader's Recommended page under the Wave 2 text-engine blend, measured over the engine's own pages for AniList reading lists, keyed by MangaBaka id. Separate tag from page-share-latest so older builds keep their matching table. An aggregate only: one share per series, no per-user row, and the tooling refuses a fold-limited evaluation build. Assets on this tag are replaced in place, so the download URL is stable."
  }
  pagesharefeel = [pscustomobject]@{
    Name       = "pagesharefeel"
    Label      = "Page-share table (Wave 2 feel vectors)"
    Tag        = "page-share-feel-v2-latest"
    Fetcher    = "build-page-share.py"
    WorkingDb  = ""
    ExportDb   = "page-share-feel.db"
    PackOnly   = $true
    MinPairs   = 1000
    Notes      = "How often each series lands on a reader's Recommended page under the Wave 2 feel-vector blend, measured over the engine's own pages for AniList reading lists, keyed by MangaBaka id. Separate tag from page-share-feel-latest so older builds keep their matching table. An aggregate only: one share per series, no per-user row, and the tooling refuses a fold-limited evaluation build. Assets on this tag are replaced in place, so the download URL is stable."
  }
  ranker = [pscustomobject]@{
    Name       = "ranker"
    Label      = "Recommendation ranker"
    Tag        = "ranker-v1-latest"
    Fetcher    = "pack-ranker.cs build"
    WorkingDb  = ""
    ExportDb   = "ranker.db"
    PackOnly   = $true
    PackTool   = "pack-ranker.cs"
    MinPairs   = 1000
    Notes      = "A small tree model that ranks Maki's personal recommendations from its channel scores, plus the page-share table built from that model's own pages for AniList reading lists, keyed by MangaBaka id. The model holds weights only: no reader, series list or per-user row. The page-share table is an aggregate, one share per series. Assets on this tag are replaced in place, so the download URL is stable."
  }
  searchprofiles = [pscustomobject]@{
    Name       = "searchprofiles"
    Label      = "Search profiles"
    Tag        = "search-profiles-latest"
    Fetcher    = "build-search-profiles.py"
    WorkingDb  = ""
    ExportDb   = "search-profiles.db"
    PackOnly   = $true
    MinPairs   = 10000
    Notes      = "Structured English search profiles (premise, tone, character dynamics, reader appeal) plus Arctic-256 vectors, keyed by MangaBaka id, for Maki's descriptive and semantic search. Written by an AI model (Qwen4) from each series' public catalogue metadata; contains no user data. Assets on this tag are replaced in place, so the download URL is stable."
  }
  cohorts = [pscustomobject]@{
    Name       = "cohorts"
    Label      = "Reader cohorts"
    Tag        = "reader-cohorts-latest"
    Fetcher    = "build-reader-cohorts.cs"
    WorkingDb  = "coread-graph.db"
    ExportDb   = "reader-cohorts.db"
    WorkingArg = "--work"
    OutArg     = "--out"
    IsBuild    = $true
    DumpDb     = "mangabaka.full.db"
    TasteDb    = "taste-vectors.db"
    MinPairs   = 20000
    Notes      = "What groups of AniList readers finished and scored, keyed by MangaBaka id, for Maki's 'readers like you' surfaces. An aggregate only, and one with no user axis at all: every row describes a group or a series, cohort membership is never written down, the tooling refuses to publish a file carrying a per-user table, and it also refuses a fold-limited evaluation build. Assets on this tag are replaced in place, so the download URL is stable."
  }
}

$selected = switch ($Graph) {
  "both" { @($profiles.reco, $profiles.coread) }
  "all"  { @($profiles.reco, $profiles.coread, $profiles.taste, $profiles.feel, $profiles.cohorts, $profiles.ease) }
  default { @($profiles[$Graph]) }
}

function Confirm-Step {
  param([string]$Message)
  $resp = Read-Host "$Message [y/N]"
  return $resp -match '^[Yy]'
}

function Require-Command {
  param([string]$Name, [string]$Hint)
  if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
    throw "$Name not found on PATH. $Hint"
  }
}

# Windows PowerShell turns a native command's stderr into ErrorRecords, which
# $ErrorActionPreference = "Stop" would treat as a failure - and dotnet reports progress on stderr.
# Run with it relaxed and judge by the exit code instead. Out-Host consumes stdout as each line
# arrives, so a long step prints live rather than dumping at the end.
function Invoke-Native {
  param([scriptblock]$Command)
  $prev = $ErrorActionPreference
  $ErrorActionPreference = "Continue"
  try { & $Command | Out-Host; return $LASTEXITCODE }
  finally { $ErrorActionPreference = $prev }
}

Require-Command -Name "dotnet" -Hint "Install the .NET SDK (the export/pack tools are file-based C# apps)."
if (-not $SkipExport -and ($selected | Where-Object { $_.IsPython })) {
  Require-Command -Name "python" -Hint "build-ease-table.py needs Python with numpy and scipy."
}
if ($Publish) {
  Require-Command -Name "gh" -Hint "Install the GitHub CLI: https://cli.github.com"
}

New-Item -ItemType Directory -Path $ArtifactsDir -Force | Out-Null

$repoSlug = if ($Publish) { (& gh repo view --json nameWithOwner --jq .nameWithOwner) } else { "<owner>/<repo>" }
$packTool = Join-Path $PSScriptRoot "graph-artifact.cs"

Write-Host "artifacts dir : $ArtifactsDir"
Write-Host "graphs        : $(($selected | ForEach-Object { $_.Name }) -join ', ')"
Write-Host ""

$built = @()

foreach ($g in $selected) {
  Write-Host "===== $($g.Name) -> tag '$($g.Tag)' =====" -ForegroundColor Cyan

  $workDb = Join-Path $ArtifactsDir $g.WorkingDb
  $edgesDb = Join-Path $ArtifactsDir $g.ExportDb
  $outDir = Join-Path $ArtifactsDir "out\$($g.Name)"
  $floor = if ($MinPairs -gt 0) { $MinPairs } else { $g.MinPairs }

  # 1. Fold the working graph into the shippable pair table.
  if ($g.PackOnly) {
    if (-not (Test-Path $edgesDb)) { throw "No $edgesDb. Build it with $($g.Fetcher) first (see its header)." }
    Write-Host "Packing $edgesDb as it stands." -ForegroundColor Cyan
  } elseif ($SkipExport) {
    if (-not (Test-Path $edgesDb)) { throw "-SkipExport was given but $edgesDb does not exist." }
    Write-Host "Skipping export; packing $edgesDb as it stands." -ForegroundColor Cyan
  } else {
    if (-not (Test-Path $workDb)) {
      if ($g.IsBuild) {
        throw "No $workDb. Run: dotnet run distribution/fetch-coread-graph.cs -- fetch"
      }
      throw "No $workDb. Run: dotnet run distribution/$($g.Fetcher) -- fetch"
    }

    $fetcher = Join-Path $PSScriptRoot $g.Fetcher
    $exportExit = if ($g.IsBuild) {
      # build-taste-vectors.cs and build-reader-cohorts.cs have no fetch/export split - they are
      # flags-only tools that build directly from the working co-read graph. No `export` verb.
      #
      # The cohort builder reads two more inputs, and both default to a bare `.artifacts/` that is
      # wrong the moment -ArtifactsDir points elsewhere. A missing dump errors loudly; a taste
      # artifact resolved from the wrong folder would silently cluster in the wrong item space.
      $extra = @()
      if ($g.DumpDb) { $extra += "--dump"; $extra += (Join-Path $ArtifactsDir $g.DumpDb) }
      if ($g.TasteDb) { $extra += "--taste"; $extra += (Join-Path $ArtifactsDir $g.TasteDb) }
      if ($g.EmbeddingsDb) { $extra += "--embeddings"; $extra += (Join-Path $ArtifactsDir $g.EmbeddingsDb) }
      if ($g.RecoDb) { $extra += "--reco"; $extra += (Join-Path $ArtifactsDir $g.RecoDb) }
      if ($g.PSObject.Properties.Name -contains "ExtraArgs" -and $g.ExtraArgs) { $extra += $g.ExtraArgs }
      if ($g.IsPython) {
        # build-ease-table.py writes generatedAt, trainedReaders and trainingFold into its meta
        # table, which graph-artifact.cs then insists on.
        Invoke-Native { & python $fetcher $g.WorkingArg $workDb $g.OutArg $edgesDb @extra }
      } else {
        Invoke-Native { & dotnet run $fetcher -- $g.WorkingArg $workDb $g.OutArg $edgesDb @extra }
      }
    } else {
      Invoke-Native { & dotnet run $fetcher -- export $g.WorkingArg $workDb --out-db $edgesDb }
    }
    if ($exportExit -ne 0) { throw "Exporting the $($g.Name) graph failed - nothing packed." }
  }

  # 2. Validate and pack.
  if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
  New-Item -ItemType Directory -Path $outDir -Force | Out-Null

  $tool = if ($g.PSObject.Properties.Name -contains "PackTool" -and $g.PackTool) { Join-Path $PSScriptRoot $g.PackTool } else { $packTool }
  $packExit = Invoke-Native { & dotnet run $tool -- $g.Name $edgesDb $outDir $floor }
  if ($packExit -ne 0) { throw "Validating/packing the $($g.Name) graph failed - nothing packed." }

  $manifestPath = Join-Path $outDir "manifest.json"
  $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
  $archivePath = Join-Path $outDir $manifest.fileName

  # The client polls the manifest, so it has to carry the URL the asset will have once uploaded.
  $manifest | Add-Member -NotePropertyName url -NotePropertyValue `
    "https://github.com/$repoSlug/releases/download/$($g.Tag)/$($manifest.fileName)" -Force

  $compactArchivePath = $null
  $compactFileName = $null
  if ($manifest.PSObject.Properties.Name -contains "compact" -and $manifest.compact) {
    $compactFileName = $manifest.compact.fileName
    $compactArchivePath = Join-Path $outDir $compactFileName
    $manifest.compact | Add-Member -NotePropertyName url -NotePropertyValue `
      "https://github.com/$repoSlug/releases/download/$($g.Tag)/$compactFileName" -Force
  }

  # Not Set-Content -Encoding utf8: Windows PowerShell writes a BOM, and .NET's Utf8JsonReader
  # treats a leading BOM as an invalid start of a value - the client would fail to parse this.
  [System.IO.File]::WriteAllText(
    $manifestPath,
    ($manifest | ConvertTo-Json -Depth 5),
    (New-Object System.Text.UTF8Encoding $false))

  Write-Host ""
  Write-Host "  artifact : $archivePath ($([math]::Round((Get-Item $archivePath).Length / 1MB, 1)) MB)"
  if ($compactArchivePath) {
    Write-Host "  compact  : $compactArchivePath ($([math]::Round((Get-Item $compactArchivePath).Length / 1MB, 1)) MB)"
  }
  # Each kind counts a different thing, and printing a graph's field names against a taste or
  # cohort manifest rendered as "pairs : over series" - an empty line that reads like a broken pack
  # rather than like the wrong field.
  $counts = if ($manifest.PSObject.Properties.Name -contains "pairCount") {
    "$($manifest.pairCount) pairs over $($manifest.seriesCount) series"
  } elseif ($manifest.PSObject.Properties.Name -contains "weightCount") {
    "$($manifest.weightCount) weights over $($manifest.itemCount) seeds, $($manifest.trainedReaders) readers"
  } elseif ($manifest.PSObject.Properties.Name -contains "rowCount") {
    "$($manifest.rowCount) series from $($manifest.readers) pages"
  } elseif ($manifest.PSObject.Properties.Name -contains "cohortItemCount") {
    "$($manifest.cohortItemCount) cohort rows over $($manifest.itemCount) series, $($manifest.cohortCount) cohorts"
  } else {
    "$($manifest.itemCount) vectors at $($manifest.dimensions) dims"
  }
  Write-Host "  counts   : $counts"
  Write-Host "  sha256   : $($manifest.sha256)"
  Write-Host ""

  $built += [pscustomobject]@{
    Profile = $g; ArchivePath = $archivePath; CompactArchivePath = $compactArchivePath; ManifestPath = $manifestPath; FileName = $manifest.fileName; CompactFileName = $compactFileName
  }
}

if (-not $Publish) {
  Write-Host "Dry run - nothing uploaded. Re-run with -Publish to upload." -ForegroundColor Cyan
  exit 0
}

Write-Host "About to upload to ${repoSlug}:" -ForegroundColor Yellow
foreach ($b in $built) {
  $assetsText = if ($b.CompactFileName) { "$($b.FileName) + $($b.CompactFileName) + manifest.json" } else { "$($b.FileName) + manifest.json" }
  Write-Host "  $($b.Profile.Name) -> tag '$($b.Profile.Tag)': $assetsText"
}
Write-Host "This is public and replaces whatever is on those tags now." -ForegroundColor Yellow
if (-not (Confirm-Step "Upload?")) {
  Write-Host "Stopped. Artifacts left in $ArtifactsDir."
  exit 1
}

foreach ($b in $built) {
  # A missing release is expected for the first publish of a tag.
  $viewExit = Invoke-Native { & gh release view $b.Profile.Tag --json tagName | Out-Null }
  if ($viewExit -ne 0) {
    Write-Host "Creating release '$($b.Profile.Tag)'…"
    # Not the Latest release: UpdateCheckService reads releases/latest for the app version.
    & gh release create $b.Profile.Tag --title $b.Profile.Label --notes $b.Profile.Notes --latest=false
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed for $($b.Profile.Tag)" }
  }

  $uploadFiles = @($b.ArchivePath)
  if ($b.CompactArchivePath) { $uploadFiles += $b.CompactArchivePath }
  $uploadFiles += $b.ManifestPath
  & gh release upload $b.Profile.Tag @uploadFiles --clobber
  if ($LASTEXITCODE -ne 0) { throw "gh release upload failed for $($b.Profile.Tag)" }
  Write-Host "Uploaded $($b.Profile.Name): https://github.com/$repoSlug/releases/download/$($b.Profile.Tag)/manifest.json" -ForegroundColor Green
}
