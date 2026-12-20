[CmdletBinding()]
param(
  [string]$Version = "0.0.1-local",
  [string]$SourceCommit,
  [string]$FrontendDist,
  [string]$OutDir = "out/native/win-x64",
  [switch]$Pack,
  [switch]$PreviousReleases
)
$ErrorActionPreference = "Stop"
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "../..")
Set-Location $repoRoot
$version = $Version -replace '^v', ''
if (-not $SourceCommit) { $SourceCommit = (git rev-parse HEAD).Trim() }
$out = Join-Path $repoRoot $OutDir
$app = Join-Path $out "app"
$server = Join-Path $app "server"
$releases = Join-Path $out "releases"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $server, $releases | Out-Null
if (-not $FrontendDist) {
  Write-Host "== Building the frontend ==" -ForegroundColor Cyan
  Push-Location frontend
  try {
    npm ci --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) { throw "npm ci failed" }
    npm run build
    if ($LASTEXITCODE -ne 0) { throw "npm run build failed" }
  } finally { Pop-Location }
  $FrontendDist = "frontend/dist"
}
$versionArgs = @("-p:Version=$version", "-p:InformationalVersion=$version+$SourceCommit")
Write-Host "== Fetching OpenVINO ==" -ForegroundColor Cyan
& (Join-Path $PSScriptRoot "../openvino/fetch.ps1") -Rid win-x64
Write-Host "== Fetching 7-Zip ==" -ForegroundColor Cyan
& (Join-Path $PSScriptRoot "../7zip/fetch.ps1") -Rid win-x64
Write-Host "== Publishing Maki.Api (win-x64, self-contained) ==" -ForegroundColor Cyan
dotnet publish src/Maki.Api/Maki.Api.csproj -c Release -r win-x64 --self-contained true `
  -p:SkipFrontendBuild=true -p:MakiOpenVino=true -p:MakiSevenZip=true -o $server @versionArgs
if ($LASTEXITCODE -ne 0) { throw "Publishing Maki.Api failed" }
foreach ($file in @("7z.exe", "7z.dll", "License.txt", "LGPL-2.1.txt")) {
  if (-not (Test-Path (Join-Path $server "7zip/$file"))) { throw "The publish is missing 7zip/$file from .artifacts/7zip/win-x64" }
}
$pinned = (Get-Content (Join-Path $PSScriptRoot "../openvino/pins.env")) -match '^OPENVINO_WIN_X64_FILES=' |
  ForEach-Object { ($_ -split '=', 2)[1].Trim('"') -split '\s+' } | Where-Object { $_ }
foreach ($file in $pinned) {
  if (-not (Test-Path (Join-Path $server "openvino/$file"))) { throw "The publish is missing openvino/$file from .artifacts/openvino/win-x64" }
}
$wwwroot = Join-Path $server "wwwroot"
if (Test-Path $wwwroot) { Remove-Item $wwwroot -Recurse -Force }
Copy-Item -Recurse (Resolve-Path $FrontendDist) $wwwroot
Write-Host "== Publishing Maki.Desktop (win-x64, self-contained) ==" -ForegroundColor Cyan
dotnet publish src/Maki.Desktop/Maki.Desktop.csproj -c Release -r win-x64 --self-contained true `
  -o $app @versionArgs
if ($LASTEXITCODE -ne 0) { throw "Publishing Maki.Desktop failed" }
Copy-Item LICENSE, THIRD_PARTY_NOTICES.md $app
Write-Host "== Self-test ==" -ForegroundColor Cyan
& (Join-Path $server "Maki.Api.exe") --selftest
if ($LASTEXITCODE -ne 0) { throw "Maki.Api --selftest failed" }
Write-Host "== Start against an empty config folder ==" -ForegroundColor Cyan
$config = Join-Path ([IO.Path]::GetTempPath()) "maki-smoke-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $config | Out-Null
'{ "Port": 8997 }' | Set-Content (Join-Path $config "config.json")
$env:MAKI_CONFIG_DIR = $config
$env:MAKI_RUNTIME = "desktop"
$process = Start-Process (Join-Path $server "Maki.Api.exe") -PassThru -WindowStyle Hidden
try {
  $ok = $false
  foreach ($attempt in 1..120) {
    Start-Sleep -Seconds 1
    if ($process.HasExited) { throw "Maki.Api exited during startup with code $($process.ExitCode)" }
    try {
      $response = Invoke-WebRequest "http://localhost:8997/initialize.json" -UseBasicParsing -TimeoutSec 5
      if ($response.StatusCode -eq 200) { $ok = $true; break }
    } catch { }
  }
  if (-not $ok) { throw "Maki.Api did not answer /initialize.json within two minutes" }
  $index = Invoke-WebRequest "http://localhost:8997/" -UseBasicParsing -TimeoutSec 5
  if ($index.Content -notmatch '<div id="root">') { throw "The SPA shell was not served" }
  Write-Host "Started and served the SPA" -ForegroundColor Green
} finally {
  if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
  Remove-Item Env:MAKI_CONFIG_DIR, Env:MAKI_RUNTIME
  Start-Sleep -Seconds 1
  Remove-Item $config -Recurse -Force -ErrorAction SilentlyContinue
}
if (-not $Pack) {
  Write-Host "Built $app (not packed; pass -Pack for Setup.exe and the update feed)" -ForegroundColor Green
  return
}
if ($PreviousReleases) {
  Write-Host "== Fetching the previous release for a delta ==" -ForegroundColor Cyan
  vpk download github --repoUrl https://github.com/OrbitMPGH/Maki --channel win -o $releases
  if ($LASTEXITCODE -ne 0) { Write-Host "No previous release to build a delta from" -ForegroundColor Yellow }
}
Write-Host "== Packing with Velopack ==" -ForegroundColor Cyan
vpk pack --packId Maki.Desktop --packVersion $version --packDir $app --mainExe Maki.exe `
  --packTitle Maki --packAuthors Maki --icon src/Maki.Desktop/maki.ico --runtime win-x64 --channel win -o $releases
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed" }
Write-Host "== Building the installer with Inno Setup ==" -ForegroundColor Cyan
$iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
if (-not $iscc) {
  $iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) { throw "Inno Setup 6 is not installed (winget install JRSoftware.InnoSetup)" }
$fileVersion = ($version -replace '[-+].*$', '') + '.0'
& $iscc /Q "/DAppVersion=$version" "/DFileVersion=$fileVersion" `
  "/DVelopackSetup=$(Join-Path $releases 'Maki.Desktop-win-Setup.exe')" "/O$out" distribution/native/windows-setup.iss
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed" }
Write-Host "Packed into $releases and $(Join-Path $out 'Maki-Setup.exe')" -ForegroundColor Green
Get-ChildItem $releases, (Join-Path $out 'Maki-Setup.exe') | Format-Table Name, Length
