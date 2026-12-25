import { createHash } from 'node:crypto'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import type { Plugin, PluginOption } from 'vite'
import { defineConfig, mergeConfig } from 'vitest/config'
import { BaseSequencer, type Reporter, type TestSpecification } from 'vitest/node'
import { playwright } from '@vitest/browser-playwright'

const dirname = path.dirname(fileURLToPath(import.meta.url))

// Known heavy story files that use helper wrappers or multi-second renders/gestures so they always start first.
const HEAVY_STORY_BOOST: Record<string, number> = JSON.parse(
  fs.readFileSync(path.join(dirname, '.storybook/heavyStoryWeights.json'), 'utf8'),
)

// Start the heaviest full-page/interactive story files first so workers finish together without a tail straggler.
class StoryWeightSequencer extends BaseSequencer {
  async sort(files: TestSpecification[]) {
    const weighted = files.map((spec) => {
      let weight = 1
      try {
        const rel = path.relative(dirname, spec.moduleId).replace(/\\/g, '/')
        const boosted = HEAVY_STORY_BOOST[rel]
        if (boosted !== undefined) {
          weight = boosted
        } else {
          const content = fs.readFileSync(spec.moduleId, 'utf8')
          const exports = content.match(/^export\s+const\s+/gm)?.length ?? 1
          const plays = content.match(/\bplay\s*[:(]/g)?.length ?? 0
          const acts = content.match(/\b(?:userEvent\.|waitFor\(|findBy)/g)?.length ?? 0
          weight = (rel.startsWith('src/pages/') ? 2.5 : 1) * (exports + plays * 3 + acts * 1.5)
        }
      } catch {
        // Non-readable or virtual test spec keeps default weight.
      }
      return { spec, weight }
    })
    weighted.sort((a, b) => b.weight - a.weight || a.spec.moduleId.localeCompare(b.spec.moduleId))
    return weighted.map((entry) => entry.spec)
  }
}

// When invoked with `--project unit`, skip importing and initializing the Storybook Vitest plugin
// (which loads Storybook + scans all 275 story files before running 3 unit test files).
const projectArgIndex = process.argv.indexOf('--project')
const unitOnly = projectArgIndex >= 0 && process.argv[projectArgIndex + 1] === 'unit'
// Scale workers with available cores (each worker is a single Playwright page with isolate: false).
const workerCount = Math.min(16, Math.max(4, Math.floor(os.cpus().length / 2)))

const standaloneVitest = process.env.VITEST === 'true' && process.env.VITEST_STORYBOOK !== 'true'
const fastJsxRuntime = path.resolve(dirname, '.storybook/fastJsxRuntime.ts')
const babelCacheDir = path.resolve(dirname, 'node_modules/.cache/maki-lingui-babel')

function wrapBabelPluginWithDiskCache(plugin: Plugin): Plugin {
  const originalTransform = plugin.transform
  if (!originalTransform) return plugin
  const origHandler = typeof originalTransform === 'function' ? originalTransform : originalTransform.handler
  if (!origHandler) return plugin

  let cacheDirReady = false
  let linguiStamp = 'v1'
  try {
    const stat = fs.statSync(path.resolve(dirname, 'lingui.config.js'))
    linguiStamp = `v1:${stat.mtimeMs}:${stat.size}`
  } catch {
    // Missing lingui config uses static version stamp.
  }

  const cachedHandler: typeof origHandler = async function (this, code, id, opts) {
    if (!code.includes('@lingui/core/macro') && !code.includes('@lingui/react/macro')) {
      return undefined
    }
    const moduleType = opts?.moduleType ?? 'js'
    const key = createHash('sha1')
      .update(linguiStamp)
      .update('\0')
      // Lingui drops the message text in production, which is how the stories run and the unit tests don't.
      .update(process.env.NODE_ENV ?? '')
      .update('\0')
      .update(moduleType)
      .update('\0')
      .update(id)
      .update('\0')
      .update(code)
      .digest('hex')
    const cacheFile = path.join(babelCacheDir, `${key}.json`)

    try {
      const hit = fs.readFileSync(cacheFile, 'utf8')
      const parsed = JSON.parse(hit) as { code: string; map: unknown } | null
      return parsed === null ? undefined : (parsed as Awaited<ReturnType<typeof origHandler>>)
    } catch {
      // Cache miss; run Babel transform below.
    }

    const result = await origHandler.call(this, code, id, opts)
    try {
      if (!cacheDirReady) {
        fs.mkdirSync(babelCacheDir, { recursive: true })
        cacheDirReady = true
      }
      const payload =
        result && typeof result === 'object' && 'code' in result
          ? JSON.stringify({ code: result.code, map: result.map ?? null })
          : typeof result === 'string'
            ? JSON.stringify({ code: result, map: null })
            : 'null'
      const tmp = `${cacheFile}.${process.pid}.${Math.random().toString(36).slice(2)}.tmp`
      fs.writeFileSync(tmp, payload)
      try {
        fs.renameSync(tmp, cacheFile)
      } catch {
        try {
          fs.unlinkSync(tmp)
        } catch {
          // Concurrent shard already wrote this cache entry.
        }
      }
    } catch {
      // Disk cache write is best-effort.
    }
    return result
  }

  return {
    ...plugin,
    transform:
      typeof originalTransform === 'function'
        ? cachedHandler
        : {
            ...originalTransform,
            handler: cachedHandler,
          },
  }
}

async function cacheBabelPlugins(plugins: PluginOption[] | undefined): Promise<PluginOption[] | undefined> {
  if (!plugins) return plugins
  const out: PluginOption[] = []
  for (const item of plugins) {
    const resolved = await item
    if (!resolved) {
      out.push(resolved)
    } else if (Array.isArray(resolved)) {
      out.push(await cacheBabelPlugins(resolved))
    } else if (resolved.name === '@rolldown/plugin-babel') {
      out.push(wrapBabelPluginWithDiskCache(resolved))
    } else {
      out.push(resolved)
    }
  }
  return out
}

// Keep background tabs unthrottled so concurrent worker pages never stall timers/rAF.
const launchOptions = {
  args: [
    '--disable-background-timer-throttling',
    '--disable-backgrounding-occluded-windows',
    '--disable-renderer-backgrounding',
  ],
}

const unitProject = {
  extends: true as const,
  test: {
    name: 'unit',
    include: ['src/**/*.test.{ts,tsx}'],
    // A page of its own per file: on a shared one, vi.mock comes too late for a module an earlier file loaded,
    // so whether a test passed depended on which files ran before it.
    isolate: true,
    browser: {
      enabled: true,
      provider: playwright({ contextOptions: { reducedMotion: 'reduce' }, launchOptions }),
      headless: true,
      viewport: { width: 1280, height: 800 },
      instances: [{ browser: 'chromium' as const }],
    },
  },
}

// vite.config.ts exports a function, which mergeConfig refuses, so it is resolved per env first.
// Vitest says nothing about a test that passed on a retry. check:all picks these lines out.
const retriedStories: Reporter = {
  onTestCaseResult(test) {
    const retries = test.diagnostic()?.retryCount ?? 0
    if (retries > 0) console.log(`retried x${retries}: ${test.module.relativeModuleId} > ${test.name}`)
  },
}

export default defineConfig(async (env) => {
  if (unitOnly) {
    const [{ default: babel }, { linguiTransformerBabelPreset }] = await Promise.all([
      import('@rolldown/plugin-babel'),
      import('@lingui/vite-plugin'),
    ])
    const linguiBabel = await babel({ presets: [linguiTransformerBabelPreset()] })
    return {
      cacheDir: path.resolve(dirname, 'node_modules/.vite-unit'),
      plugins: [wrapBabelPluginWithDiskCache(linguiBabel as unknown as Plugin)],
      resolve: {
        alias: {
          '@locales': path.resolve(dirname, '../locales'),
        },
      },
      optimizeDeps: {
        // Listed so a test file that brings them in late (useReaderProgress.test.tsx renders with JSX) cannot
        // make Vite re-optimise mid-run, which fails that file's import on a cold cache.
        include: [
          'react',
          'react/jsx-dev-runtime',
          'react-dom/client',
          '@tanstack/react-query',
          'idb',
          '@microsoft/signalr',
          '@lingui/core',
          '@lingui/react',
        ],
      },
      test: {
        maxWorkers: workerCount,
        projects: [unitProject],
      },
    }
  }

  const { default: viteConfig } = await import('./vite.config')
  const baseViteConfig = viteConfig(env)
  if (standaloneVitest && baseViteConfig.plugins) {
    baseViteConfig.plugins = await cacheBabelPlugins(baseViteConfig.plugins)
  }

  // Production React for stories only: its build has no `act`, which the unit tests need.
  const productionReact = standaloneVitest
    ? {
        define: {
          'process.env.NODE_ENV': JSON.stringify('production'),
        },
        resolve: {
          alias: [
            { find: /^react$/, replacement: path.resolve(dirname, 'node_modules/react/cjs/react.production.js') },
            { find: /^react-dom$/, replacement: path.resolve(dirname, 'node_modules/react-dom/cjs/react-dom.production.js') },
            { find: /^react-dom\/client$/, replacement: path.resolve(dirname, 'node_modules/react-dom/cjs/react-dom-client.production.js') },
            { find: /^scheduler$/, replacement: path.resolve(dirname, 'node_modules/scheduler/cjs/scheduler.production.js') },
            { find: /^react\/jsx-dev-runtime$/, replacement: fastJsxRuntime },
            { find: /^react\/jsx-runtime$/, replacement: fastJsxRuntime },
          ],
        },
      }
    : {}

  const storybookProjects = [
    {
      extends: true as const,
      ...productionReact,
      plugins: [
        (await import('@storybook/addon-vitest/vitest-plugin')).storybookTest({
          configDir: path.join(dirname, '.storybook'),
          storybookScript: 'npm run storybook -- --no-open',
        }),
        {
          name: 'maki-shard-cache-dir',
          config(cfg: { cacheDir?: string }) {
            const shard = process.env.MAKI_STORYBOOK_SHARD
            if (shard && cfg.cacheDir) {
              return { cacheDir: `${cfg.cacheDir}-s${shard}` }
            }
          },
        },
      ],
      test: {
        name: 'storybook',
        // Past the 15 s one findBy may wait (.storybook/preview.tsx), so a miss names its element.
        testTimeout: 30_000,
        // On CI runners MSW intermittently misses a request (it reaches Vite's proxy instead), and
        // whichever story was running fails; a different handful each run. A broken story still
        // fails every attempt.
        // check:all runs the stories beside the .NET tests, so it gets the same and lists what it retried.
        retry: process.env.CI || process.env.MAKI_STORY_RETRY ? 2 : 0,
        // A fresh iframe per file reloads the whole app 202 times: 97% of a CI run, and each
        // closing iframe churns MSW's service worker clients. The preview resets state per story.
        isolate: false,
        sequence: {
          sequencer: StoryWeightSequencer,
        },
        browser: {
          enabled: true,
          // Paired with TestMotion in .storybook/preview.tsx: Mantine skips its transitions.
          provider: playwright({
            contextOptions: { reducedMotion: 'reduce' },
            launchOptions,
          }),
          headless: true,
          // Vitest defaults to a 414px phone viewport, which would test every page's mobile
          // layout. Stories that want a phone set `parameters.viewport` themselves.
          viewport: { width: 1280, height: 800 },
          instances: [{ browser: 'chromium' as const }],
        },
      },
    },
  ]

  return mergeConfig(baseViteConfig, {
    // Lazily imported pages pull these in mid-run; Vite then optimizes them and reloads the test
    // ("Vite unexpectedly reloaded a test"), which on a cold cache (CI) fails whatever was running.
    optimizeDeps: {
      include: [
        'react',
        'react-dom',
        'react-dom/client',
        ...(standaloneVitest ? [] : ['react/jsx-dev-runtime']),
        'react-router-dom',
        '@mantine/core',
        '@mantine/hooks',
        '@mantine/charts',
        '@tanstack/react-query',
        'recharts',
        'sonner',
        'qrcode',
        '@microsoft/signalr',
        'idb',
        'msw',
        'msw/browser',
        '@lingui/core',
        '@lingui/react',
        'storybook/test',
      ],
    },
    test: {
      maxWorkers: workerCount,
      ...(process.env.MAKI_STORY_RETRY ? { reporters: ['default', retriedStories] } : {}),
      projects: [...storybookProjects, unitProject],
    },
  })
})
