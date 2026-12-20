import { createHash } from 'node:crypto'
import { readdirSync, readFileSync, statSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { brotliCompressSync, constants, gzipSync } from 'node:zlib'
import { defineConfig, loadEnv, type Plugin } from 'vite'
import react from '@vitejs/plugin-react'
import babel from '@rolldown/plugin-babel'
import { linguiTransformerBabelPreset } from '@lingui/vite-plugin'
import { serviceWorker } from './vite/sw-plugin.ts'
import { splitCatalogs } from './vite/catalog-split.ts'
import { splitIcons } from './vite/icon-split.ts'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const COMPRESSIBLE = /\.(?:js|css|html|svg|json|webmanifest|txt|xml)$/
const MIN_BYTES = 1024

function precompress(): Plugin {
  let outDir = ''
  const walk = (dir: string): string[] =>
    readdirSync(dir).flatMap((name) => { const full = path.join(dir, name); return statSync(full).isDirectory() ? walk(full) : [full] })
  return {
    name: 'maki:precompress',
    apply: 'build',
    configResolved(config) { outDir = path.resolve(config.root, config.build.outDir) },
    closeBundle() {
      for (const file of walk(outDir)) {
        if (!COMPRESSIBLE.test(file)) continue
        const source = readFileSync(file)
        if (source.length < MIN_BYTES) continue
        const br = brotliCompressSync(source, { params: { [constants.BROTLI_PARAM_QUALITY]: constants.BROTLI_MAX_QUALITY, [constants.BROTLI_PARAM_SIZE_HINT]: source.length } })
        const gz = gzipSync(source, { level: constants.Z_BEST_COMPRESSION })
        if (br.length < source.length) writeFileSync(`${file}.br`, br)
        if (gz.length < source.length) writeFileSync(`${file}.gz`, gz)
      }
    },
  }
}

function catalogMap(): Plugin {
  let base = '/'
  return {
    name: 'maki:catalog-map',
    apply: 'build',
    configResolved(config) { base = config.base },
    transformIndexHtml: {
      order: 'post',
      handler(_html, ctx) {
        const files: Record<string, string> = {}
        for (const file of Object.keys(ctx.bundle ?? {})) {
          const locale = file.match(/^assets\/catalog-(.+?)-[\w-]{8}\.js$/)?.[1]
          if (locale) files[locale] = `${base}${file}`
        }
        if (Object.keys(files).length === 0) return undefined
        return [{ tag: 'meta', attrs: { name: 'maki-catalogs', content: JSON.stringify(files) }, injectTo: 'head-prepend' }]
      },
    },
  }
}

function hashThemeInit(): Plugin {
  let base = '/'
  let hashedFile = ''
  return {
    name: 'maki:hash-theme-init',
    apply: 'build',
    configResolved(config) { base = config.base },
    generateBundle() {
      const source = readFileSync(path.join(__dirname, 'public/theme-init.js'))
      const hash = createHash('sha256').update(source).digest('hex').slice(0, 8)
      hashedFile = `assets/theme-init-${hash}.js`
      this.emitFile({ type: 'asset', fileName: hashedFile, source })
    },
    transformIndexHtml: {
      order: 'post',
      handler(html) {
        if (!hashedFile) return undefined
        return html.replace('src="/theme-init.js"', `src="${base}${hashedFile}"`)
      },
    },
  }
}

function preloadFonts(): Plugin {
  let base = '/'
  return {
    name: 'maki:preload-fonts',
    apply: 'build',
    configResolved(config) { base = config.base },
    transformIndexHtml: {
      order: 'post',
      handler(_html, ctx) {
        const tags = []
        for (const file of Object.keys(ctx.bundle ?? {})) {
          if (
            /^assets\/onest-latin-wght-normal-[\w-]+\.woff2$/.test(file) ||
            /^assets\/bricolage-grotesque-latin-wght-normal-[\w-]+\.woff2$/.test(file)
          ) { tags.push({ tag: 'link', attrs: { rel: 'preload', as: 'font', type: 'font/woff2', crossorigin: '', href: `${base}${file}` }, injectTo: 'head-prepend' as const }) }
        }
        return tags.length > 0 ? tags : undefined
      },
    },
  }
}

function routeMap(): Plugin {
  let base = '/'
  return {
    name: 'maki:route-map',
    apply: 'build',
    configResolved(config) { base = config.base },
    transformIndexHtml: {
      order: 'post',
      handler(_html, ctx) {
        const bundle = ctx.bundle ?? {}
        const collectImports = (entryFile: string, skip: Set<string>): string[] => {
          const seen = new Set<string>()
          const result: string[] = []
          const visit = (file: string) => {
            if (seen.has(file) || skip.has(file)) return
            seen.add(file)
            result.push(`${base}${file}`)
            const item = bundle[file]
            if (item && item.type === 'chunk') {
              const css = (item as { viteMetadata?: { importedCss?: Set<string> } }).viteMetadata?.importedCss
              if (css) {
                for (const c of css) {
                  if (!seen.has(c) && !skip.has(c)) { seen.add(c); result.push(`${base}${c}`) }
                }
              }
              for (const dep of item.imports) visit(dep)
            }
          }
          visit(entryFile)
          return result
        }
        const entrySkip = new Set<string>()
        for (const [file, item] of Object.entries(bundle)) {
          if (item.type === 'chunk' && item.isEntry) {
            const stack = [file]
            while (stack.length > 0) {
              const cur = stack.pop()!
              if (entrySkip.has(cur)) continue
              entrySkip.add(cur)
              const chunk = bundle[cur]
              if (chunk && chunk.type === 'chunk') { for (const dep of chunk.imports) stack.push(dep) }
            }
          }
        }
        const files: Record<string, string[]> = {}
        for (const file of Object.keys(bundle)) {
          if (/^assets\/HomePage-[\w-]+\.js$/.test(file)) files.home = collectImports(file, entrySkip)
          else if (/^assets\/LibraryPage-[\w-]+\.js$/.test(file)) files.library = collectImports(file, entrySkip)
          else if (/^assets\/DiscoverPage-[\w-]+\.js$/.test(file)) files.discover = collectImports(file, entrySkip)
          else if (/^assets\/SeriesDetailPage-[\w-]+\.js$/.test(file)) files.series = collectImports(file, entrySkip)
          else if (/^assets\/ReaderPage-[\w-]+\.js$/.test(file)) files.reader = collectImports(file, entrySkip)
        }
        if (Object.keys(files).length === 0) return undefined
        return [{ tag: 'meta', attrs: { name: 'maki-routes', content: JSON.stringify(files) }, injectTo: 'head-prepend' }]
      },
    },
  }
}

export default defineConfig(({ mode }) => {
  const api = loadEnv(mode, __dirname, 'MAKI_').MAKI_API_URL || 'http://localhost:8990'
  return {
    plugins: [
      react(), serviceWorker(), hashThemeInit(), preloadFonts(), catalogMap(), routeMap(), precompress(), splitCatalogs(), splitIcons(),
      babel({ presets: [linguiTransformerBabelPreset()] }),
    ],
    resolve: { alias: { '@locales': path.resolve(__dirname, '../locales'), '@': path.resolve(__dirname, 'src'), '@sb': path.resolve(__dirname, '.storybook') } },
    build: {
      rolldownOptions: {
        output: {
          chunkFileNames: (chunk) => {
            const m = chunk.facadeModuleId?.match(/[\\/]locales[\\/]([^\\/]+)[\\/]client\.po(?:\?slice=([\w-]+))?$/)
            if (m) { const [, locale, slice] = m; return slice ? `assets/locale-${slice}-${locale}-[hash].js` : `assets/catalog-${locale}-[hash].js` }
            return 'assets/[name]-[hash].js'
          },
          codeSplitting: {
            minSize: 30_000,
            groups: [
              { name: 'icons-shared', test: /^\0maki-icon:/, minShareCount: 2, minSize: 0, priority: 15 },
              {
                name: 'vendor-react',
                test: /[\\/]node_modules[\\/](?:react|react-dom|scheduler|react-router|react-router-dom|@tanstack[\\/]react-query|@tanstack[\\/]query-core)[\\/]/, priority: 25,
              },
              {
                name: 'vendor-mantine', test: /[\\/]node_modules[\\/](?:@mantine[\\/]core|@mantine[\\/]hooks|@floating-ui)[\\/]/, priority: 20,
              },
              {
                name: 'vendor-signalr', test: /[\\/]node_modules[\\/]@microsoft[\\/]signalr[\\/]/, priority: 25,
              },
              {
                name: 'app-core',
                test: /[\\/]src[\\/](?!pages[\\/](?:stats|settings|reader|ActivityPage|SeriesDetailPage|DiscoverPage|HealthPage|ImportPage|ScrobblePage)|components[\\/](?:settings|upgrades|ImportReviewModal|discover|series|notes|NotificationsSection|ImportListsSection|ConnectionSettingsCard|SeriesFilesSection|ManageSourcesModal|SourceMappingsSection|SourceCompareModal|RelinkFilesModal|SetupWizard|pageconversion)|api[\\/](?:stats|upgrades|sources|pageConversion|recommendations|importLists|requests|inbox|push|scrobble|health|backup|logs|reader|following|shortlist|customRails|releases|animeResume|ratings|seriesReadingStats)|lib[\\/](?:enhance|glossary)|styles[\\/])/,
                minShareCount: 3, priority: 10,
              },
            ],
          },
        },
      },
    },
    server: {
      port: Number(process.env.PORT) || 5173, fs: { allow: ['..'] },
      proxy: { '/api': { target: api, changeOrigin: false }, '/initialize.json': { target: api, changeOrigin: false }, '/signalr': { target: api, ws: true, changeOrigin: false } },
    },
  }
})
