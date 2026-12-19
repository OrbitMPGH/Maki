<#
.SYNOPSIS
  Starts a throwaway Maki container for docs/release-checklist.md on fresh copies of the fixtures.
  Pass -Fresh for an empty config, or -Reuse <run-dir> to switch images on an existing run folder.
#>
[CmdletBinding()]
param(
  [string]$Image = "ghcr.io/orbitmpgh/maki:rc",
  [int]$Port = 8990,
  [string]$Name = "maki-test",
  [switch]$Fresh,
  [string]$Reuse
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$template = Join-Path $repoRoot ".release-test\template"
$run = if ($Reuse) { (Resolve-Path $Reuse).Path } else { Join-Path $repoRoot ".release-test\runs\$(Get-Date -Format 'yyyyMMdd-HHmmss')" }

function Copy-Tree([string]$From, [string]$To) {
  New-Item -ItemType Directory -Force $To | Out-Null
  & robocopy $From $To /E /NFL /NDL /NJH /NJS /NP | Out-Null
  if ($LASTEXITCODE -ge 8) { throw "Copying $From failed (robocopy exit code $LASTEXITCODE)" }
}

if (-not $Reuse -and -not (Test-Path (Join-Path $template "import"))) { throw "No import template. Run: node scripts/release-test/make-import.mjs" }
if (-not $Reuse -and -not $Fresh -and -not (Test-Path (Join-Path $template "config"))) { throw "No config template. Run scripts/release-test/seed-config.ps1, or pass -Fresh." }

& docker info *> $null
if ($LASTEXITCODE -ne 0) { throw "Docker is not running. Start Docker Desktop and try again." }

if (-not $Reuse) {
  Write-Host "Preparing $run"
  Copy-Tree (Join-Path $template "import") (Join-Path $run "import")
  New-Item -ItemType Directory -Force (Join-Path $run "library") | Out-Null
  if ($Fresh) { New-Item -ItemType Directory -Force (Join-Path $run "config") | Out-Null }
  else { Copy-Tree (Join-Path $template "config") (Join-Path $run "config") }
}

if (& docker ps -aq --filter "name=^/$Name$") { & docker stop -t 60 $Name | Out-Null; & docker rm $Name | Out-Null }
& docker run -d --name $Name -p "${Port}:8990" `
  -v "$(Join-Path $run 'config'):/config" -v "$(Join-Path $run 'library'):/library" -v "$(Join-Path $run 'import'):/import" $Image | Out-Null
if ($LASTEXITCODE -ne 0) { throw "docker run failed" }

$lan = Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway -and $_.NetAdapter.Status -eq "Up" } | ForEach-Object { $_.IPv4Address.IPAddress } | Select-Object -First 1

@"

Running $Image as $Name
  Secure:    http://localhost:$Port
  Insecure:  $(if ($lan) { "http://${lan}:$Port" } else { "no LAN address found" })
  Files:     $run
  Login:     $(if ($Fresh) { "none yet, first-run setup" } else { "see $(Join-Path $template 'README.txt')" })
  Logs:      docker logs -f $Name
  Stop:      docker rm -f $Name
"@ | Write-Host
