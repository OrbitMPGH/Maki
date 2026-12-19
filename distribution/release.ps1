<#
.SYNOPSIS
  Interactive release flow: run tests, frontend build and i18n catalogue gates, merge dev -> main
  (real merge commit, never squash), tag, generate git-cliff notes, create GitHub release, and
  rebase dev onto main. Pass -Pr <num> to merge an open dev -> main PR on GitHub instead.
#>
[CmdletBinding()]
param([int]$Pr = 0)

. (Join-Path $PSScriptRoot "_common.ps1")
$repoRoot = Initialize-RepoRoot

$requiredTools = [ordered]@{
  "git"       = "Install Git."
  "dotnet"    = "Install the .NET SDK: https://dotnet.microsoft.com/download"
  "npm"       = "Install Node.js: https://nodejs.org"
  "git-cliff" = "Install with: cargo install git-cliff"
  "gh"        = "Install the GitHub CLI: https://cli.github.com"
}
foreach ($t in $requiredTools.Keys) { Require-Command $t $requiredTools[$t] }
if (git status --porcelain) { throw "Working tree has uncommitted changes. Commit or stash first." }

Write-Step "`n== Step 1: tests, frontend build and catalogues =="
Write-Host "dotnet test Maki.sln -c Release (this builds first, give it a minute)"
Invoke-Checked { dotnet test "$repoRoot\Maki.sln" -c Release --nologo } `
  "Tests failed (dotnet test exited {0}). Fix them before releasing - nothing was merged, tagged or pushed."
Write-Host "All tests passed." -ForegroundColor Green

$frontendDir = Join-Path $repoRoot "frontend"
Push-Location $frontendDir
try {
  if (-not (Test-Path (Join-Path $frontendDir "node_modules"))) {
    Write-Host "node_modules missing - running npm ci"
    Invoke-Checked { npm ci } "npm ci failed (exit {0}). Nothing was merged, tagged or pushed."
  }
  Write-Host "npm run build (tsc -b + vite build)"
  Invoke-Checked { npm run build } "Frontend build failed (npm run build exited {0}). Fix it before releasing - nothing was merged, tagged or pushed."

  Write-Host "npx lingui extract --clean (catalogues must already be committed)"
  Invoke-Checked { npx lingui extract --clean } "lingui extract failed (exit {0}). Nothing was merged, tagged or pushed."
  Invoke-Checked { npm run i18n:check } "Server keys are out of sync (npm run i18n:check exited {0}). Run 'npm run i18n:sync' in frontend/, commit locales/, then re-run. Nothing was merged, tagged or pushed."

  $staleCatalogues = git diff --name-only -- "$repoRoot\locales"
  if ($staleCatalogues) {
    throw ("Extraction changed locales/ - the catalogues in git are stale:`n  " +
      ($staleCatalogues -join "`n  ") +
      "`nReview and commit what extract produced (then translate it, see scripts/i18n/TRANSLATING-AGENT.md) and re-run. Nothing was merged, tagged or pushed.")
  }

  Write-Host "npm run i18n:validate (placeholders, ICU syntax, plural categories)"
  Invoke-Checked { npm run i18n:validate } "Translations are structurally broken (npm run i18n:validate exited {0}). Nothing was merged, tagged or pushed."
  Write-Host "npm run i18n:bundle (only English may load eagerly)"
  Invoke-Checked { npm run i18n:bundle } "A non-English catalogue is in the eager bundle (npm run i18n:bundle exited {0}). Nothing was merged, tagged or pushed."
} finally { Pop-Location }
Write-Host "Frontend build and catalogue gates passed." -ForegroundColor Green

Write-Step "`n== Step 2: which release =="
git fetch origin --quiet --tags
git fetch origin main dev --quiet

$prevTag = git describe --tags --abbrev=0 --tags origin/main 2>$null
if ($LASTEXITCODE -ne 0 -or -not $prevTag) {
  $prevTag = $null
  Write-Host "No previous tag found on main - this looks like the first release." -ForegroundColor Yellow
} else {
  Write-Host "Previous tag on main: $prevTag" -ForegroundColor Green
}

$newTag = Read-Host "New release tag (e.g. v0.13.0)"
if ($newTag -notmatch '^v\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
  throw "Tag must look like vX.Y.Z or vX.Y.Z-<prerelease> (got '$newTag')"
}
if (git rev-parse -q --verify "refs/tags/$newTag" 2>$null) { throw "Tag '$newTag' already exists." }

Write-Step "`n== Step 3: checking dev =="
git checkout dev --quiet
if (git status --porcelain) { throw "dev has uncommitted changes. Commit or stash first." }

$localDev = (git rev-parse dev).Trim()
$remoteDev = (git rev-parse origin/dev).Trim()
if ($localDev -ne $remoteDev) {
  throw "Local dev ($($localDev.Substring(0,7))) doesn't match origin/dev ($($remoteDev.Substring(0,7))). Pull or push dev first."
}

$pending = git log main..dev --oneline
if (-not $pending) {
  Write-Host "dev has nothing new relative to main." -ForegroundColor Yellow
  if (-not (Confirm-Step "Continue anyway?")) { Write-Host "Aborted."; exit 1 }
} else {
  Write-Host "Commits about to ship (main..dev):" -ForegroundColor Green
  Write-Host $pending
}

if ($Pr) {
  $prInfo = gh pr view $Pr --json state,baseRefName,headRefName,headRefOid,url | ConvertFrom-Json
  if ($LASTEXITCODE -ne 0 -or -not $prInfo) { throw "Could not read PR #$Pr with gh." }
  if ($prInfo.state -ne "OPEN") { throw "PR #$Pr is $($prInfo.state), not open." }
  if ($prInfo.baseRefName -ne "main" -or $prInfo.headRefName -ne "dev") {
    throw "PR #$Pr is $($prInfo.headRefName) -> $($prInfo.baseRefName), expected dev -> main."
  }
  if ($prInfo.headRefOid -ne $remoteDev) {
    throw "PR #$Pr head ($($prInfo.headRefOid.Substring(0,7))) doesn't match origin/dev ($($remoteDev.Substring(0,7))). Re-fetch and re-run."
  }
  Write-Host "Using PR #$Pr ($($prInfo.url))" -ForegroundColor Green
  $mergePrompt = "Proceed with merging PR #$Pr into main?"
} else {
  $mergePrompt = "Proceed with merging dev into main?"
}
if (-not (Confirm-Step $mergePrompt)) { Write-Host "Aborted."; exit 1 }

Write-Step "`n== Step 4: merging dev -> main =="
if ($Pr) {
  # --merge (never --squash) preserves granular history for git-cliff; --match-head-commit guards tested SHA.
  Invoke-Checked { gh pr merge $Pr --merge --subject "Merge dev into main: $newTag" --match-head-commit $remoteDev } `
    "gh pr merge failed (exit {0}). Check the PR's required checks and mergeability, then re-run."
  git fetch origin main --quiet
  git checkout main --quiet
  Invoke-Checked { git merge --ff-only origin/main } `
    "Local main can't fast-forward to origin/main. Reset it (git checkout main; git reset --hard origin/main), then tag $newTag manually."
} else {
  git checkout main --quiet
  git pull --ff-only origin main
  git merge dev --no-ff -m "Merge dev into main: $newTag"
  if ($LASTEXITCODE -ne 0) {
    git merge --abort
    throw "Merge conflict. Resolve manually (git checkout main; git merge dev), commit, then re-run this script."
  }
}

Write-Step "`n== Step 5: check before tagging =="
Write-Host (git log --oneline -8 | Out-String)
$tagPrompt = if ($Pr) { "Create tag $newTag on this commit?" } else { "Push main and create tag $newTag on this commit?" }
if (-not (Confirm-Step $tagPrompt)) {
  $msg = if ($Pr) { "PR #$Pr is merged on GitHub but no tag was created. Tag manually when ready." }
         else     { "Merge is committed locally on main but not pushed. Push/tag manually when ready, or re-run this script." }
  Write-Host $msg -ForegroundColor Yellow
  exit 1
}

if (-not $Pr) { git push origin main }
git tag -a $newTag -m $newTag
git push origin $newTag
Write-Host "Tagged and pushed $newTag." -ForegroundColor Green

Write-Step "`n== Step 6: generating release notes =="
$notesFile = Join-Path $env:TEMP "maki-release-notes-$newTag.md"
$cliffArgs = @(if ($prevTag) { "$prevTag..$newTag" }) + @("--tag", $newTag, "--strip", "header", "-o", $notesFile)
git-cliff @cliffArgs
Write-Host "`n--- $notesFile ---" -ForegroundColor Green
Get-Content $notesFile | Write-Host
Write-Host "---`n"

Write-Step "`n== Step 7: publish GitHub release =="
if (-not (Confirm-Step "Create GitHub release $newTag with the notes above?")) {
  Write-Host "Tag $newTag is pushed but no release was created. Notes kept at: $notesFile" -ForegroundColor Yellow
  Write-Host "Create it later with: gh release create $newTag --notes-file `"$notesFile`"" -ForegroundColor Yellow
  exit 1
}
Invoke-Checked { gh release create $newTag --title $newTag --notes-file $notesFile } `
  "gh release create failed. Notes kept at: $notesFile"

Write-Step "`n== Step 8: cleanup =="
Remove-Item $notesFile -Force
Write-Host "Removed $notesFile" -ForegroundColor Green

Write-Step "`n== Step 9: sync dev onto main =="
git checkout dev --quiet
git fetch origin --quiet
git rebase main
if ($LASTEXITCODE -ne 0) {
  git rebase --abort
  Write-Host "Rebasing dev onto main failed - resolve manually:`n  git checkout dev; git rebase main`nthen: git push origin dev --force-with-lease" -ForegroundColor Yellow
  exit 1
}
git push origin dev --force-with-lease
Write-Host "dev rebased onto main and pushed." -ForegroundColor Green
Write-Step "`nRelease $newTag done."
