import { createHash } from 'node:crypto'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import type { Plugin, PluginOption } from 'vite'
import { defineConfig, mergeConfig } from 'vitest/config'
import { BaseSequencer, type TestSpecification } from 'vitest/node'
import { playwright } from '@vitest/browser-playwright'

const dirname = path.dirname(fileURLToPath(import.meta.url))
const HEAVY_STORY_BOOST: Record<string, number> = JSON.parse(fs.readFileSync(path.join(dirname, '.storybook/heavyStoryWeights.json'), 'utf8'))

class StoryWeightSequencer extends BaseSequencer {
  async sort(files: TestSpecification[]) {
    const weighted = files.map((spec) => {
      let weight = 1
      try {
        const rel = path.relative(dirname, spec.moduleId).replace(/\\/g, '/')
        const boosted = HEAVY_STORY_BOOST[rel]
        if (boosted !== undefined) { weight = boosted } else {
          const content = fs.readFileSync(spec.moduleId, 'utf8')
          const exports = content.match(/^export\s+const\s+/gm)?.length ?? 1
          const plays = content.match(/\bplay\s*[:(]/g)?.length ?? 0
          const acts = content.match(/\b(?:userEvent\.|waitFor\(|findBy)/g)?.length ?? 0
          weight = (rel.startsWith('src/pages/') ? 2.5 : 1) * (exports + plays * 3 + acts * 1.5)
        }
      } catch {
      }
      return { spec, weight }
    })
    weighted.sort((a, b) => b.weight - a.weight || a.spec.moduleId.localeCompare(b.spec.moduleId))
    return weighted.map((entry) => entry.spec)
  }
}
const projectArgIndex = process.argv.indexOf('--project')
const unitOnly = projectArgIndex >= 0 && process.argv[projectArgIndex + 1] === 'unit'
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
  try { const stat = fs.statSync(path.resolve(dirname, 'lingui.config.js')); linguiStamp = `v1:${stat.mtimeMs}:${stat.size}` } catch {
    // Missing lingui config uses static version stamp.
  }
  const cachedHandler: typeof origHandler = async function (this, code, id, opts) {
    if (!code.includes('@lingui/core/macro') && !code.includes('@lingui/react/macro')) { return undefined }
    const moduleType = opts?.moduleType ?? 'js'
    const key = createHash('sha1') .update(linguiStamp) .update('\0') .update(moduleType) .update('\0') .update(id) .update('\0') .update(code) .digest('hex')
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
      if (!cacheDirReady) { fs.mkdirSync(babelCacheDir, { recursive: true }); cacheDirReady = true }
      const payload =
        result && typeof result === 'object' && 'code' in result
          ? JSON.stringify({ code: result.code, map: result.map ?? null })
          : typeof result === 'string' ? JSON.stringify({ code: result, map: null }) : 'null'
      const tmp = `${cacheFile}.${process.pid}.${Math.random().toString(36).slice(2)}.tmp`
      fs.writeFileSync(tmp, payload)
      try { fs.renameSync(tmp, cacheFile) } catch {
        try { fs.unlinkSync(tmp) } catch {
          // Concurrent shard already wrote this cache entry.
        }
      }
    } catch {
      // Disk cache write is best-effort.
    }
    return result
  }
  return { ...plugin, transform: typeof originalTransform === 'function' ? cachedHandler : { ...originalTransform, handler: cachedHandler } }
}

async function cacheBabelPlugins(plugins: PluginOption[] | undefined): Promise<PluginOption[] | undefined> {
  if (!plugins) return plugins
  const out: PluginOption[] = []
  for (const item of plugins) {
    const resolved = await item
    if (!resolved) { out.push(resolved) } else if (Array.isArray(resolved)) { out.push(await cacheBabelPlugins(resolved)) } else if (resolved.name === '@rolldown/plugin-babel') { out.push(wrapBabelPluginWithDiskCache(resolved)) } else { out.push(resolved) }
  }
  return out
}
const unitProject = {
  extends: true as const,
  test: {
    name: 'unit',
    include: ['src/**/*.test.{ts,tsx}'],
    isolate: false,
    browser: {
      enabled: true, provider: playwright({ contextOptions: { reducedMotion: 'reduce' } }), headless: true,
      viewport: { width: 1280, height: 800 }, instances: [{ browser: 'chromium' as const }],
    },
  },
}

export default defineConfig(async (env) => {
  if (unitOnly) {
    const [{ default: babel }, { linguiTransformerBabelPreset }, { splitIcons }] = await Promise.all([import('@rolldown/plugin-babel'), import('@lingui/vite-plugin'), import('./vite/icon-split.ts')])
    const linguiBabel = await babel({ presets: [linguiTransformerBabelPreset()] })
    return {
      cacheDir: path.resolve(dirname, 'node_modules/.vite-unit'), plugins: [splitIcons(), wrapBabelPluginWithDiskCache(linguiBabel as unknown as Plugin)],
      resolve: { alias: { '@locales': path.resolve(dirname, '../locales'), '@': path.resolve(dirname, 'src'), '@sb': path.resolve(dirname, '.storybook') } },
      optimizeDeps: { include: ['react', 'react/jsx-runtime', 'react/jsx-dev-runtime', 'react-dom/client', '@tanstack/react-query', 'idb', '@microsoft/signalr', '@lingui/core', '@lingui/react'] },
      test: { maxWorkers: workerCount, projects: [unitProject] },
    }
  }
  const { default: viteConfig } = await import('./vite.config')
  const baseViteConfig = viteConfig(env)
  if (standaloneVitest && baseViteConfig.plugins) { baseViteConfig.plugins = await cacheBabelPlugins(baseViteConfig.plugins) }
  const productionReact = standaloneVitest
    ? {
        define: { 'process.env.NODE_ENV': JSON.stringify('production') },
        resolve: {
          alias: [
            { find: /^react$/, replacement: path.resolve(dirname, 'node_modules/react/cjs/react.production.js') },
            { find: /^react-dom$/, replacement: path.resolve(dirname, 'node_modules/react-dom/cjs/react-dom.production.js') },
            { find: /^react-dom\/client$/, replacement: path.resolve(dirname, 'node_modules/react-dom/cjs/react-dom-client.production.js') },
            { find: /^scheduler$/, replacement: path.resolve(dirname, 'node_modules/scheduler/cjs/scheduler.production.js') },
            { find: /^react\/jsx-dev-runtime$/, replacement: fastJsxRuntime }, { find: /^react\/jsx-runtime$/, replacement: fastJsxRuntime },
          ],
        },
      }
    : {}
  const storybookProjects = [
    {
      extends: true as const,
      ...productionReact,
      plugins: [
        (await import('@storybook/addon-vitest/vitest-plugin')).storybookTest({ configDir: path.join(dirname, '.storybook'), storybookScript: 'npm run storybook -- --no-open' }),
        {
          name: 'maki-shard-cache-dir',
          config(cfg: { cacheDir?: string }) {
            const shard = process.env.MAKI_STORYBOOK_SHARD
            if (shard && cfg.cacheDir) { return { cacheDir: `${cfg.cacheDir}-s${shard}` } }
          },
        },
      ],
      test: {
        name: 'storybook',
        retry: process.env.CI ? 2 : 0,
        isolate: false,
        sequence: { sequencer: StoryWeightSequencer },
        browser: {
          enabled: true,
          provider: playwright({
            contextOptions: { reducedMotion: 'reduce' },
            launchOptions: { args: ['--disable-background-timer-throttling', '--disable-backgrounding-occluded-windows', '--disable-renderer-backgrounding'] },
          }),
          headless: true,
          viewport: { width: 1280, height: 800 },
          instances: [{ browser: 'chromium' as const }],
        },
      },
    },
  ]
  return mergeConfig(baseViteConfig, {
    optimizeDeps: {
      include: [
        'react', 'react-dom', 'react-dom/client', ...(standaloneVitest ? [] : ['react/jsx-dev-runtime']), 'react-router-dom', '@mantine/core', '@mantine/hooks', '@mantine/charts',
        '@tanstack/react-query', 'recharts', 'sonner', 'qrcode', '@microsoft/signalr', 'idb', 'msw', 'msw/browser', '@lingui/core', '@lingui/react', 'storybook/test',
      ],
    },
    test: { maxWorkers: workerCount, projects: [...storybookProjects, unitProject] },
  })
})
