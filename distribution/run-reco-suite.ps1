<#
.SYNOPSIS
  Runs the whole recommendation measurement suite and writes one comparable log.

.DESCRIPTION
  The v3 baseline, and the thing every later change is read against. A single knob swept by hand
  against one label set is how a channel gets tuned into looking good on the population that
  produced its own training data; this runs every mode against every label set in one go so that
  cannot happen quietly.

  Modes:
    single    one seed, graded on that seed's neighbours in the label graph. The "More like this"
              rail's shape.
    small     three seeds. Where the centroid starts competing with the seed queries, so anything
              touching attribution moves here and not in `single`.
    library   real reading lists with a slice held out. n is a population rather than one install,
              and the only mode that measures the whole-library Recommendations tab.

  Label sets, and why there are four:
    reco      AniList + MAL submitted pairs.       Vote channel forced off.
    coread    AniList reading-list co-occurrence.  Co-read channel forced off.
    mu        MangaUpdates' own category derivation. INDEPENDENT of both, 96.5% novel pairs, but
              partly tag-derived - not the primary grader for a tag change.
    mu-human  MangaUpdates human submissions.      Independent and clean, only 7,036 series wide.

  The first two share a population with everything the recommender learns from. The MangaUpdates
  pair does not, which is the only reason a behaviourally-trained channel can be graded honestly.

  `library` runs with --negatives, which adds the `neg` column: what share of a reader's held-out
  DISLIKED titles still made the top 40. It is the only place the avoid channel can be measured at
  all, because a pair graph says which titles go together and never which one somebody disliked.
  Read it with nDCG beside it - a variant that returns fewer titles of any kind moves both.

  The avoid channel SHIPS as of v5.2, so `default` now means `EmbeddingMath.Weights.Avoid` 12 with
  `AvoidNeutralize.Relative` and `AvoidBlend.Product`. `noavoid` is the baseline it has to be read
  against, the same way `nocrowd` and `notaste` are for theirs, and `avoidnone12` is the old raw
  cosine at the same coefficient, kept so the neutralization can still be priced on its own. What
  decided v5.2 was `pop` and nDCG; the `dial` gate was NOT met, so read `eval-reco.cs dial` beside
  these rows rather than assuming this table covers it.

  The same variants then run over the judged panel (distribution/eval-panel.tsv): 300 fixed seeds
  whose top 10 picks are graded against stored judgements instead of a label graph. That table is
  the only one here that can see a good pick nobody labelled, and the only one with a column for
  story and feel. Picks with no judgement yet are written to .artifacts/eval/judge-queue.tsv for
  distribution/judge-pairs.py.

  The EASE channel SHIPS as of v7 at weight 4 on personal recommendations, so `default` runs it
  from <Config>/ease-table.db when that file is there (and without it when it is not, as the app
  does). `noease` is its baseline. `rail` never runs it. In `library` mode with -LibraryFold the
  installed table must be a fold-limited build too, or the eval refuses the run; pass it with
  -LibraryEase.

  Feel vectors (`default` and `rail` read them) are trained on the co-read pairs and the vote
  pairs, so the eval forces them off on `--labels reco` and `--labels coread` and on `library`
  without -LibraryFold. Those rows grade the text vectors. With -LibraryFold the installed
  feel-vectors.db must be a fold-limited build, or pass one with -LibraryFeel.

  `rail` is the series-page "More like this" rail as it ships: the vote graph at its single-seed
  weight, co-read off, the taste vectors on, diversity 0.15. It is a default variant so the cost
  of that choice is printed on every run. `railtaste` is the rail without the votes and
  `railcontent` without the taste vectors either, the two rails that shipped before it. Against
  the reco labels the eval switches the votes off, so `rail` reads as `railtaste` in those steps.

.PARAMETER Split
  dev (default), confirm or all. Sweeps and fits run on dev. A default changes only after one
  confirming run on `confirm` agrees in sign with an interval that excludes zero. `all` is the
  request set every row before v7 was scored on.

.PARAMETER Variants
  Which variants to score. Defaults to the shipped configuration against the no-crowd baseline.
  Later phases pass their own, e.g. -Variants default,"anc:tagancestordecay=0.5".

.PARAMETER Config
  MAKI_CONFIG_DIR for the run. Defaults to .simulated, which holds a copy of a production config
  directory. THE GRAPH ARTIFACTS HAVE TO BE IN IT: their absence is a silent no-op that reads as
  "the channel did nothing" rather than as a missing file.

.PARAMETER Quick
  Smaller request counts for a shape check. Not a result.

.EXAMPLE
  ./distribution/run-reco-suite.ps1
  The full v3 baseline, roughly an hour.

.EXAMPLE
  ./distribution/run-reco-suite.ps1 -Variants default,v4 -Log .artifacts/eval/phase1.log
#>
[CmdletBinding()]
param(
  [string[]]$Variants = @(
    "nocrowd", "default", "rail", "noavoid", "noease",
    "avoidnone12:avoidneutralize=none,avoidweight=12"),
  [string]$Config = "",
  [int]$Requests = 500,
  [int]$Libraries = 400,
  [switch]$Quick,
  [switch]$NoFeel,
  [string]$LibraryFold = "",
  [string]$LibraryEase = "",
  [string]$LibraryFeel = "",
  [ValidateSet("dev", "confirm", "all")]
  [string]$Split = "dev",
  [switch]$NoPanel,
  [string]$Log = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
Set-Location $repoRoot

# powershell.exe -File does not split a comma-separated argument into an array (only -Command
# does), so "-Variants a,b" arrives as one string. Split here so both invocation styles work.
$Variants = @($Variants | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

# Both directories are git-ignored and live in the main checkout, so a run from a worktree names
# them through the environment instead of finding them beside the script.
if (-not $Config) {
  $Config = if ($env:MAKI_CONFIG_DIR) { $env:MAKI_CONFIG_DIR } else { Join-Path $repoRoot ".simulated" }
}
$env:MAKI_CONFIG_DIR = $Config
$artifacts = if ($env:MAKI_ARTIFACTS_DIR) { $env:MAKI_ARTIFACTS_DIR } else { Join-Path $repoRoot ".artifacts" }
$env:MAKI_ARTIFACTS_DIR = $artifacts

$resultsDir = Join-Path $artifacts "eval"
New-Item -ItemType Directory -Path $resultsDir -Force | Out-Null
if (-not $Log) { $Log = Join-Path $resultsDir "suite-$(Get-Date -Format 'yyyyMMdd-HHmmss').log" }

if ($Quick) { $Requests = 40; $Libraries = 30 }

foreach ($f in @("mangabaka.db", "embeddings.db", "reco-edges.db", "coread-edges.db")) {
  if (-not (Test-Path (Join-Path $Config $f))) {
    Write-Warning "$f is missing from $Config. A missing graph reads as 'the channel did nothing'."
  }
}
if (-not (Test-Path (Join-Path $artifacts "mu-edges.db"))) {
  throw "No .artifacts/mu-edges.db. Build it: dotnet run distribution/build-mu-graph.cs"
}

# A file-based app caches its build under %TEMP%\dotnet\runfile, so a suite run started right after
# editing a default in src/ would score the PREVIOUS build, silently and for every row in the table.
$runfileCache = Join-Path $env:TEMP "dotnet\runfile"
if (Test-Path $runfileCache) { Remove-Item -Recurse -Force $runfileCache }

Write-Host ""
Write-Host "config   : $Config"
Write-Host "variants : $($Variants -join ', ')"
Write-Host "requests : $Requests pair-mode, $Libraries libraries, split $Split"
Write-Host "log      : $Log"
Write-Host ""

$tool = Join-Path $PSScriptRoot "eval-reco-labels.cs"
$started = Get-Date

function Invoke-Suite {
  param([string]$Title, [string[]]$EvalArgs)
  Write-Host ""
  Write-Host "===== $Title" -ForegroundColor Cyan
  "`n===== $Title" | Add-Content -Path $Log

  $dotnetArgs = @("run", $tool, "--") + $EvalArgs + $Variants
  # Windows PowerShell turns a native command's stderr into ErrorRecords, which "Stop" would treat
  # as failure, and dotnet reports progress on stderr. Relax it and judge by the exit code.
  $prev = $ErrorActionPreference
  $ErrorActionPreference = "Continue"
  try {
    & dotnet @dotnetArgs 2>&1 | Tee-Object -FilePath $Log -Append
    if ($LASTEXITCODE -ne 0) { Write-Warning "$Title exited $LASTEXITCODE" }
  } finally { $ErrorActionPreference = $prev }
}

$feel = if ($NoFeel) { @() } else { @("--feel") }

foreach ($labels in @("reco", "coread", "mu", "mu-human")) {
  Invoke-Suite -Title "single / $labels" -EvalArgs (@(
    "single", "--labels", $labels, "--requests", "$Requests", "--split", $Split, "--strata") + $feel)
  Invoke-Suite -Title "small / $labels" -EvalArgs (@(
    "small", "--labels", $labels, "--requests", "$Requests", "--split", $Split, "--per-request", "3") + $feel)
}

# The judged panel. Its dev set is for comparing variants; the holdout set is judged once per
# release and is deliberately not part of this script.
$panel = Join-Path $PSScriptRoot "eval-panel.tsv"
if (-not $NoPanel -and (Test-Path $panel)) {
  Invoke-Suite -Title "panel / judged" -EvalArgs @("single", "--panel", $panel)
}

# `library` ignores --labels entirely: it holds out a slice of a real reading list and asks for it
# back, and forces the co-read channel off because those lists ARE its training data.
#
# THE BEHAVIOURAL ARTIFACT NEEDS THE SAME TREATMENT AND CANNOT GET IT BY BEING SWITCHED OFF, because
# holding it out is not a flag, it is a different artifact. Pass -LibraryFold k/n together with a
# taste-vectors.db built by `build-taste-vectors.cs --fold-out k/n`, and the eval will refuse the
# run outright if the installed artifact was trained on the fold being graded. Without it, library
# mode grades a model against readers it learned from and the number is meaningless.
$libraryArgs = @(
  "library", "--requests", "$Libraries", "--holdout", "0.2", "--split", $Split, "--strata", "--negatives") + $feel
if ($LibraryFold) {
  $libraryArgs += @("--fold-users", $LibraryFold)
  if ($LibraryEase) { $libraryArgs += @("--ease", $LibraryEase) }
  if ($LibraryFeel) { $libraryArgs += @("--feel-vectors", $LibraryFeel) }
} elseif (Test-Path (Join-Path $Config "taste-vectors.db")) {
  Write-Warning ("A behavioural artifact is installed but -LibraryFold was not given. " +
    "The eval forces taste, EASE and feel vectors off, so library rows grade the text engine.")
}

Invoke-Suite -Title "library / held-out lists" -EvalArgs $libraryArgs

Write-Host ""
Write-Host "total elapsed: $(((Get-Date) - $started).ToString('hh\:mm\:ss'))"
Write-Host "log: $Log" -ForegroundColor Green
Write-Host ""
Write-Host "Per-request metrics are in .artifacts/eval/rr-<variant>-<labels>.csv." -ForegroundColor Yellow
Write-Host "A difference in the tables above is not a result until eval-compare.py gives it an interval:"
Write-Host "  python distribution/eval-compare.py $($Variants[-1]) $($Variants[0]) mu-human ndcg"
