#!/usr/bin/env node
// Runs Storybook Vitest stories. On local multi-core machines with no filter/shard args, splits
// story files across balanced parallel Vitest processes so each shard gets its own Chromium
// browser and avoids single-browser CDP contention. Passes through directly in CI or when custom
// args are supplied.
import { spawn } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const frontendDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../frontend')
const vitestBin = path.join(frontendDir, 'node_modules/vitest/vitest.mjs')
const extraArgs = process.argv.slice(2)
const cpus = os.cpus().length

const env = { ...process.env, STORYBOOK_DISABLE_TELEMETRY: '1', NODE_ENV: 'production' }

function runPassthrough(args) {
  const child = spawn(process.execPath, [vitestBin, '--project', 'storybook', 'run', ...args], {
    cwd: frontendDir,
    env,
    stdio: 'inherit',
  })
  child.on('exit', (code, signal) => {
    if (signal) process.kill(process.pid, signal)
    process.exit(code ?? 1)
  })
}

if (extraArgs.length > 0 || process.env.CI || cpus < 12) {
  runPassthrough(extraArgs)
} else {
  const storyPattern = /\.stories\.(?:ts|tsx|js|jsx|mjs)$/
  const heavyWeights = {
    'src/pages/LibraryPage.stories.tsx': 1200,
    'src/pages/LibraryPage.Bulk.stories.tsx': 1150,
    'src/pages/SeriesDetailPage.ChaptersBulk.stories.tsx': 1050,
    'src/pages/DiscoverPage.stories.tsx': 950,
    'src/pages/SeriesDetailPage.Dialogs.stories.tsx': 920,
    'src/pages/ActivityPage.stories.tsx': 880,
    'src/pages/reader/ReaderPage.stories.tsx': 800,
    'src/components/CatalogueBrowser.stories.tsx': 780,
    'src/pages/reader/ReaderPage.Enhance.stories.tsx': 750,
    'src/pages/StatsPage.stories.tsx': 720,
    'src/pages/AddSeriesPage.stories.tsx': 700,
    'src/pages/SeriesDetailPage.Chapters.stories.tsx': 660,
    'src/pages/SeriesDetailPage.stories.tsx': 640,
    'src/pages/reader/ReaderPage.AdaptiveScroll.stories.tsx': 620,
    'src/pages/settings/ManageSourcesModal.stories.tsx': 600,
    'src/pages/settings/UpscalingSection.stories.tsx': 590,
    'src/components/SetupWizard.stories.tsx': 580,
    'src/pages/reader/ReaderPage.Credits.stories.tsx': 560,
    'src/pages/settings/LibraryCards.stories.tsx': 550,
    'src/pages/HomePage.stories.tsx': 480,
    'src/pages/reader/ReaderGestures.stories.tsx': 450,
    'src/pages/reader/PagedView.stories.tsx': 440,
    'src/pages/StatsPage.States.stories.tsx': 400,
    'src/pages/settings/LogsSection.stories.tsx': 320,
  }
  const files = []

  function walk(dir) {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name)
      if (entry.isDirectory()) walk(full)
      else if (storyPattern.test(entry.name)) {
        const rel = path.relative(frontendDir, full).replace(/\\/g, '/')
        let weight = heavyWeights[rel]
        if (weight === undefined) {
          const content = fs.readFileSync(full, 'utf8')
          const exports = content.match(/^export\s+const\s+/gm)?.length ?? 1
          const plays = content.match(/\bplay\s*[:(]/g)?.length ?? 0
          const acts = content.match(/\b(?:userEvent\.|waitFor\(|findBy)/g)?.length ?? 0
          const pageMul = rel.startsWith('src/pages/') ? 2.5 : 1
          weight = pageMul * (exports + plays * 3 + acts * 1.5)
        }
        files.push({ rel, weight })
      }
    }
  }

  walk(path.join(frontendDir, 'src'))
  files.sort((a, b) => b.weight - a.weight || a.rel.localeCompare(b.rel))

  const shardCount = 2
  const workersPerShard = Math.max(4, Math.min(12, Math.floor((cpus * 3) / 8)))
  const buckets = Array.from({ length: shardCount }, () => ({ weight: 0, files: [] }))

  for (const file of files) {
    let lightest = buckets[0]
    for (let i = 1; i < buckets.length; i++) {
      if (buckets[i].weight < lightest.weight) lightest = buckets[i]
    }
    lightest.files.push(file.rel)
    lightest.weight += file.weight
  }

  const startedAt = performance.now()
  const stripAnsi = (s) => s.replace(/\x1b\[[0-9;]*m/g, '')

  const results = await Promise.all(
    buckets.map(
      (bucket, index) =>
        new Promise((resolve) => {
          const child = spawn(
            process.execPath,
            [
              vitestBin,
              '--project',
              'storybook',
              'run',
              '--maxWorkers',
              String(workersPerShard),
              ...bucket.files,
            ],
            { cwd: frontendDir, env: { ...env, MAKI_STORYBOOK_SHARD: String(index + 1) }, stdio: ['ignore', 'pipe', 'pipe'] },
          )
          let out = ''
          let err = ''
          child.stdout.on('data', (chunk) => {
            out += chunk
          })
          child.stderr.on('data', (chunk) => {
            err += chunk
          })
          child.on('exit', (code) => resolve({ index: index + 1, code: code ?? 1, out, err }))
        }),
    ),
  )

  const elapsedSec = ((performance.now() - startedAt) / 1000).toFixed(2)
  const failed = results.filter((r) => r.code !== 0)
  if (failed.length > 0) {
    for (const r of failed) {
      process.stderr.write(`\n--- Storybook shard ${r.index}/${shardCount} failed (exit ${r.code}) ---\n`)
      if (r.out) process.stderr.write(r.out)
      if (r.err) process.stderr.write(r.err)
    }
    process.exit(1)
  }

  let totalFiles = 0
  let totalTests = 0
  let totalSkipped = 0
  for (const r of results) {
    const clean = stripAnsi(r.out)
    const filesMatch = clean.match(/Test Files\s+(\d+)\s+passed/)
    const testsMatch = clean.match(/Tests\s+(\d+)\s+passed/)
    const skippedMatch = clean.match(/Tests\s+\d+\s+passed\s*\|\s*(\d+)\s+skipped/)
    if (filesMatch) totalFiles += Number(filesMatch[1])
    if (testsMatch) totalTests += Number(testsMatch[1])
    if (skippedMatch) totalSkipped += Number(skippedMatch[1])
  }

  const skippedText = totalSkipped > 0 ? ` | ${totalSkipped} skipped` : ''
  console.log(` Test Files  ${totalFiles} passed (${totalFiles})`)
  console.log(`      Tests  ${totalTests} passed${skippedText} (${totalTests + totalSkipped})`)
  console.log(`   Duration  ${elapsedSec}s (${shardCount} shards x ${workersPerShard} workers)`)
}
