<#
.SYNOPSIS
  Scores embedding models against the held-out, pairs, hand-written query, and/or dual evals,
  streaming progress to console and log, then runs paired comparisons via eval-compare.py.
.NOTES
  Lower -Batch for large 1024-dim encoders to avoid silent GPU thrashing in 16 GB VRAM.
#>
[CmdletBinding()]
param(
  [string[]]$Models = @("base", "large", "arctic-m", "arctic"),
  [int]$Queries = 2000,
  [switch]$Cuda,
  [switch]$Pairs,
  [switch]$HeldOut,
  [switch]$QuerySet,
  [switch]$Dual,
  [int]$Batch = 0,
  [string]$Log = ""
)

. (Join-Path $PSScriptRoot "_common.ps1")
$repoRoot = Initialize-RepoRoot
$Models = Split-CsvArg $Models

$resultsDir = Join-Path $repoRoot ".artifacts\eval"
New-Item -ItemType Directory -Path $resultsDir -Force | Out-Null
if (-not $Log) { $Log = Join-Path $resultsDir "run-$(Get-Date -Format 'yyyyMMdd-HHmmss').log" }

# fp32 always so queries match cached fp32 passage vectors; MakiOnnxGpu goes via -p: below.
$env:MAKI_EMBED_PRECISION = "fp32"
if ($Cuda) {
  . (Join-Path $PSScriptRoot "gpu-libraries.ps1")
  Write-Step "GPU libraries:"
  Initialize-GpuLibraryPath
  $env:MAKI_EMBED_PROVIDER = "cuda"
} else {
  $env:MAKI_EMBED_PROVIDER = $null
}
$env:MAKI_EMBED_BATCH = if ($Batch -gt 0) { "$Batch" } else { $null }
$env:MakiOnnxGpu = $null

$explicit = $Pairs -or $HeldOut -or $QuerySet -or $Dual
$runHeldOut = if ($explicit) { [bool]$HeldOut } else { $true }
$runPairs = if ($explicit) { [bool]$Pairs } else { $true }
$runQuerySet = [bool]$QuerySet
$runDual = [bool]$Dual
$compareMode = if ($runQuerySet) { "queries-premise" } elseif ($runHeldOut) { "clean" } else { $null }

$evalLabels = @(
  if ($runHeldOut) { "held-out ($Queries queries)" }
  if ($runPairs) { "pairs (12 queries)" }
  if ($runQuerySet) { "hand-written query set" }
  if ($runDual) { "title+description sweep ($Queries queries)" }
)
Write-Host "`nmodels   : $($Models -join ', ')"
Write-Host "evals    : $($evalLabels -join ' + ')"
Write-Host "runtime  : $(if ($Cuda) {'CUDA'} else {'CPU'}), fp32, batch $(if ($Batch -gt 0) {$Batch} else {'default'})"
Write-Host "log      : $Log`n"

$tool = Join-Path $PSScriptRoot "eval-embeddings.cs"
$started = Get-Date

function Invoke-Eval {
  param([string]$Model, [string[]]$EvalArgs, [string]$Title)
  Write-Step "===== $Title" -BlankLine
  $dotnetArgs = @("run", $tool) + $(if ($Cuda) { @("-p:MakiOnnxGpu=true") } else { @() }) + @("--", $Model) + $EvalArgs
  try {
    $null = Invoke-TeeNative { & dotnet @dotnetArgs } $Log
  } finally {
    # Undo sticky global -p:MakiOnnxGpu=true restore so later dev builds link CPU ONNX.
    if ($Cuda) { Restore-CpuOnnxRuntime }
  }
}

foreach ($m in $Models) {
  if ($runHeldOut)  { Invoke-Eval $m @("200000", "$Queries")         "$m : held-out" }
  if ($runPairs)    { Invoke-Eval $m @("pairs")                      "$m : pairs" }
  if ($runQuerySet) { Invoke-Eval $m @("queries")                    "$m : hand-written queries" }
  if ($runDual)     { Invoke-Eval $m @("dual", "200000", "$Queries") "$m : title+description" }
}

Write-Step "===== paired comparisons ($compareMode)" -BlankLine
if ($compareMode -and $Models.Count -gt 1) {
  if (-not (Get-Command python -ErrorAction SilentlyContinue)) {
    Write-Warning "python not on PATH; skipping the paired tests. Run distribution/eval-compare.py yourself."
  } else {
    $baseline = if ($Models -contains "base") { "base" } else { $Models[0] }
    foreach ($m in $Models | Where-Object { $_ -ne $baseline }) {
      $null = Invoke-TeeNative { & python (Join-Path $PSScriptRoot "eval-compare.py") $m $baseline $compareMode } $Log
      Write-Host ""
    }
  }
}

Write-Host "total elapsed: $(((Get-Date) - $started).ToString('hh\:mm\:ss'))"
Write-Host "log: $Log" -ForegroundColor Green
