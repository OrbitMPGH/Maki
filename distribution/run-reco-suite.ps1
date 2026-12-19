<#
.SYNOPSIS
  Runs the recommendation measurement suite across single, small, judged panel, and held-out
  library modes against reco, coread, mu, and mu-human label sets, logging to one file.
.NOTES
  -Split defaults to dev; promote changes only after confirming on confirm.
  -LibraryFold requires fold-limited taste/EASE/feel artifacts (pass -LibraryEase / -LibraryFeel).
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

. (Join-Path $PSScriptRoot "_common.ps1")
$repoRoot = Initialize-RepoRoot
$Variants = Split-CsvArg $Variants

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

# Clear file-based C# app cache so edits in src/ are never scored against a stale build.
$runfileCache = Join-Path $env:TEMP "dotnet\runfile"
if (Test-Path $runfileCache) { Remove-Item -Recurse -Force $runfileCache }

Write-Host "`nconfig   : $Config"
Write-Host "variants : $($Variants -join ', ')"
Write-Host "requests : $Requests pair-mode, $Libraries libraries, split $Split"
Write-Host "log      : $Log`n"

$tool = Join-Path $PSScriptRoot "eval-reco-labels.cs"
$started = Get-Date

function Invoke-Suite {
  param([string]$Title, [string[]]$EvalArgs)
  Write-Step "===== $Title" -BlankLine
  "`n===== $Title" | Add-Content -Path $Log
  $dotnetArgs = @("run", $tool, "--") + $EvalArgs + $Variants
  if ((Invoke-TeeNative { & dotnet @dotnetArgs } $Log) -ne 0) {
    Write-Warning "$Title exited $LASTEXITCODE"
  }
}

$feel = if ($NoFeel) { @() } else { @("--feel") }

foreach ($labels in @("reco", "coread", "mu", "mu-human")) {
  Invoke-Suite "single / $labels" (@("single", "--labels", $labels, "--requests", "$Requests", "--split", $Split, "--strata") + $feel)
  Invoke-Suite "small / $labels" (@("small", "--labels", $labels, "--requests", "$Requests", "--split", $Split, "--per-request", "3") + $feel)
}

$panel = Join-Path $PSScriptRoot "eval-panel.tsv"
if (-not $NoPanel -and (Test-Path $panel)) {
  Invoke-Suite "panel / judged" @("single", "--panel", $panel)
}

$libraryArgs = @("library", "--requests", "$Libraries", "--holdout", "0.2", "--split", $Split, "--strata", "--negatives") + $feel
if ($LibraryFold) {
  $libraryArgs += @("--fold-users", $LibraryFold)
  if ($LibraryEase) { $libraryArgs += @("--ease", $LibraryEase) }
  if ($LibraryFeel) { $libraryArgs += @("--feel-vectors", $LibraryFeel) }
} elseif (Test-Path (Join-Path $Config "taste-vectors.db")) {
  Write-Warning "A behavioural artifact is installed but -LibraryFold was not given. The eval forces taste, EASE and feel vectors off, so library rows grade the text engine."
}

Invoke-Suite "library / held-out lists" $libraryArgs

Write-Host "`ntotal elapsed: $(((Get-Date) - $started).ToString('hh\:mm\:ss'))"
Write-Host "log: $Log`n" -ForegroundColor Green
Write-Host "Per-request metrics are in .artifacts/eval/rr-<variant>-<labels>.csv." -ForegroundColor Yellow
Write-Host "A difference in the tables above is not a result until eval-compare.py gives it an interval:"
Write-Host "  python distribution/eval-compare.py $($Variants[-1]) $($Variants[0]) mu-human ndcg"
