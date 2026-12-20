$ErrorActionPreference = "Stop"
function Initialize-RepoRoot {
  $root = Split-Path $PSScriptRoot -Parent
  Set-Location $root
  return $root
}
function Write-Step {
  param([string]$Message, [switch]$BlankLine)
  if ($BlankLine) { Write-Host "" }
  Write-Host $Message -ForegroundColor Cyan
}
function Confirm-Step {
  param([string]$Message)
  return (Read-Host "$Message [y/N]") -match '^[Yy]'
}
function Require-Command {
  param([string]$Name, [string]$Hint)
  if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) { throw "$Name not found on PATH. $Hint" }
}
function Split-CsvArg {
  param([string[]]$Values)
  return ,@($Values | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}
function Invoke-Native {
  param([scriptblock]$Command, [switch]$Quiet)
  $prev = $ErrorActionPreference
  $ErrorActionPreference = "Continue"
  try {
    if ($Quiet) { & $Command 2>&1 | Out-Null } else { & $Command | Out-Host }
    return $LASTEXITCODE
  } finally { $ErrorActionPreference = $prev }
}
function Invoke-Checked {
  param([scriptblock]$Command, [string]$ErrorMessage, [switch]$Native)
  if ($Native) { $code = Invoke-Native $Command }
  else { & $Command; $code = $LASTEXITCODE }
  if ($code -ne 0) {
    throw $(if ($ErrorMessage.Contains('{0}')) { $ErrorMessage -f $code } else { $ErrorMessage })
  }
}
function Invoke-TeeNative {
  param([scriptblock]$Command, [string]$LogPath)
  $prev = $ErrorActionPreference
  $ErrorActionPreference = "Continue"
  try {
    & $Command 2>&1 | Tee-Object -FilePath $LogPath -Append | Out-Host
    return $LASTEXITCODE
  } finally { $ErrorActionPreference = $prev }
}
function Reset-Directory {
  param([string]$Path)
  if (Test-Path $Path) { Remove-Item $Path -Recurse -Force }
  New-Item -ItemType Directory -Path $Path -Force | Out-Null
}
function Get-FileSha256 {
  param([string]$Path)
  return (Get-FileHash $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Assert-FileSha256 {
  param([string]$Path, [string]$Expected, [string]$Label = "")
  if (-not $Label) { $Label = Split-Path $Path -Leaf }
  if ((Get-FileSha256 $Path) -ne $Expected.ToLowerInvariant()) { throw "$Label does not match the sha256 in manifest.json." }
}
function Update-ArtifactManifest {
  param([string]$OutDir, [string]$RepoSlug, [string]$Tag, [hashtable]$Extra = @{})
  $path = Join-Path $OutDir "manifest.json"
  $m = Get-Content $path -Raw | ConvertFrom-Json
  $m | Add-Member -NotePropertyName url -NotePropertyValue `
    "https://github.com/$RepoSlug/releases/download/$Tag/$($m.fileName)" -Force
  foreach ($k in $Extra.Keys) { $m | Add-Member -NotePropertyName $k -NotePropertyValue $Extra[$k] -Force }
  [IO.File]::WriteAllText($path, ($m | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding $false))
  return [pscustomobject]@{ Manifest = $m; ManifestPath = $path; ArchivePath = (Join-Path $OutDir $m.fileName); FileName = $m.fileName }
}
function Get-GitHubRepoSlug {
  param([switch]$Publish)
  if ($Publish) { return (& gh repo view --json nameWithOwner --jq .nameWithOwner) }
  return "<owner>/<repo>"
}
function Ensure-GitHubRelease {
  param([string]$Tag, [string]$Title, [string]$Notes, [string]$Repo = "")
  $repoArgs = if ($Repo) { @("--repo", $Repo) } else { @() }
  if ((Invoke-Native -Quiet { & gh release view $Tag @repoArgs --json tagName }) -ne 0) {
    Write-Host "Creating release '$Tag'$(if ($Repo) { " on $Repo" })..."
    Invoke-Checked { & gh release create $Tag @repoArgs --title $Title --notes $Notes --latest=false } `
      "gh release create failed for $Tag"
  }
}
function Publish-ArtifactReleases {
  param([object[]]$Items, [string]$RepoSlug, [string]$ArtifactsDir, [switch]$Publish)
  if (-not $Publish) {
    Write-Host "Dry run - nothing uploaded. Re-run with -Publish to upload." -ForegroundColor Cyan
    exit 0
  }
  Write-Host "About to upload to ${RepoSlug}:" -ForegroundColor Yellow
  foreach ($b in $Items) { Write-Host "  $($b.Name) -> tag '$($b.Tag)': $($b.FileName) + manifest.json" }
  Write-Host "This is public and replaces whatever is on those tags now." -ForegroundColor Yellow
  if (-not (Confirm-Step "Upload?")) {
    Write-Host "Stopped. Artifacts left in $ArtifactsDir."
    exit 1
  }
  foreach ($b in $Items) {
    Ensure-GitHubRelease -Tag $b.Tag -Title $b.Title -Notes $b.Notes
    Invoke-Checked { & gh release upload $b.Tag $b.ArchivePath $b.ManifestPath --clobber } `
      "gh release upload failed for $($b.Tag)"
    Write-Host "Uploaded $($b.Name): https://github.com/$RepoSlug/releases/download/$($b.Tag)/manifest.json" -ForegroundColor Green
  }
}
