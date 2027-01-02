import { createHash } from 'node:crypto'
import { readdirSync, readFileSync, statSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'
import { brotliCompress, constants, gzip } from 'node:zlib'
import { defineConfig, loadEnv, type Plugin } from 'vite'
import react from '@vitejs/plugin-react'
import babel from '@rolldown/plugin-babel'
import { linguiTransformerBabelPreset } from '@lingui/vite-plugin'
import { serviceWorker } from './vite/sw-plugin.ts'
import { splitCatalogs } from './vite/catalog-split.ts'
import { splitIcons } from './vite/icon-split.ts'
import { stableInlineStyles } from './vite/stable-inline-styles.ts'

const __dirname = path.dirname(fileURLToPath(import.meta.url))

// Writes a .br and a .gz beside each text asset so the API serves them as they are instead of
// compressing every response; PrecompressedFileProvider on the API side picks them by Accept-Encoding.
const COMPRESSIBLE = /\.(?:js|css|html|svg|json|webmanifest|txt|xml)$/
const MIN_BYTES = 1024
const brotliAsync = promisify(brotliCompress)
const gzipAsync = promisify(gzip)

function precompress(): Plugin {
  let outDir = ''
  const walk = (dir: string): string[] =>
    readdirSync(dir).flatMap((name) => {
      const full = path.join(dir, name)
      return statSync(full).isDirectory() ? walk(full) : [full]
    })
  return {
    name: 'maki:precompress',
    apply: 'build',
    configResolved(config) {
      outDir = path.resolve(config.root, config.build.outDir)
    },
    // Side by side on zlib's own threads: at brotli's top quality this is most of the build.
    async closeBundle() {
      await Promise.all(
        walk(outDir)
          .filter((file) => COMPRESSIBLE.test(file))
          .map(async (file) => {
            const source = readFileSync(file)
            if (source.length < MIN_BYTES) return
            const [br, gz] = await Promise.all([
              brotliAsync(source, {
                params: {
                  [constants.BROTLI_PARAM_QUALITY]: constants.BROTLI_MAX_QUALITY,
                  [constants.BROTLI_PARAM_SIZE_HINT]: source.length,
                },
              }),
              gzipAsync(source, { level: constants.Z_BEST_COMPRESSION }),
            ])
            if (br.length < source.length) writeFileSync(`${file}.br`, br)
            if (gz.length < source.length) writeFileSync(`${file}.gz`, gz)
          }),
      )
    },
  }
}

// Lists each language catalogue's built file in a meta tag, which public/theme-init.js reads to
// preload the one in use. A meta tag rather than an inline script: the CSP's script-src is 'self'.
function catalogMap(): Plugin {
  let base = '/'
  return {
    name: 'maki:catalog-map',
    apply: 'build',
    configResolved(config) {
      base = config.base
    },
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

// Emits a content-hashed copy of public/theme-init.js under assets/ and rewrites index.html to
// load it, so browser and service-worker caches never pair a new index.html with a stale boot script.
function hashThemeInit(): Plugin {
  let base = '/'
  let hashedFile = ''
  return {
    name: 'maki:hash-theme-init',
    apply: 'build',
    configResolved(config) {
      base = config.base
    },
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

// Preloads the two primary Latin variable font files so Chrome starts downloading them beside the
// JS chunks instead of discovering them only after React renders text (~100-140ms FCP/LCP saving).
function preloadFonts(): Plugin {
  let base = '/'
  return {
    name: 'maki:preload-fonts',
    apply: 'build',
    configResolved(config) {
      base = config.base
    },
    transformIndexHtml: {
      order: 'post',
      handler(_html, ctx) {
        const tags = []
        for (const file of Object.keys(ctx.bundle ?? {})) {
          if (
            /^assets\/onest-latin-wght-normal-[\w-]+\.woff2$/.test(file) ||
            /^assets\/bricolage-grotesque-latin-title-normal-[\w-]+\.woff2$/.test(file)
          ) {
            tags.push({
              tag: 'link',
              attrs: {
                rel: 'preload',
                as: 'font',
                type: 'font/woff2',
                crossorigin: '',
                href: `${base}${file}`,
              },
              injectTo: 'head-prepend' as const,
            })
          }
        }
        return tags.length > 0 ? tags : undefined
      },
    },
  }
}

// Lists the lazy route chunks (and their static transitive imports not already in the entry graph)
// for direct-entry pages (Discover, Series) so theme-init.js can modulepreload the full route
// dependency graph beside index.js instead of discovering sub-chunks in a second waterfall hop.
function routeMap(): Plugin {
  let base = '/'
  return {
    name: 'maki:route-map',
    apply: 'build',
    configResolved(config) {
      base = config.base
    },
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
                  if (!seen.has(c) && !skip.has(c)) {
                    seen.add(c)
                    result.push(`${base}${c}`)
                  }
                }
              }
              for (const dep of item.imports) visit(dep)
            }
          }
          visit(entryFile)
          return result
        }

        // Exclude chunks already preloaded by the main entry chunk so we never emit duplicates.
        const entrySkip = new Set<string>()
        for (const [file, item] of Object.entries(bundle)) {
          if (item.type === 'chunk' && item.isEntry) {
            const stack = [file]
            while (stack.length > 0) {
              const cur = stack.pop()!
              if (entrySkip.has(cur)) continue
              entrySkip.add(cur)
              const chunk = bundle[cur]
              if (chunk && chunk.type === 'chunk') {
                for (const dep of chunk.imports) stack.push(dep)
              }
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

// https://vite.dev/config/
export default defineConfig(({ mode }) => {
  // `MAKI_API_URL` in `.env.<mode>` points the proxy at a backend other than the default 8990, so
  // a second instance (another config dir, another port) can be previewed beside the main one.
  const api = loadEnv(mode, __dirname, 'MAKI_').MAKI_API_URL || 'http://localhost:8990'
  return {
    plugins: [
      react(),
      // Before precompress: both run in closeBundle, in array order, and sw.js wants a .br and .gz too.
      serviceWorker(),
      hashThemeInit(),
      preloadFonts(),
      catalogMap(),
      routeMap(),
      precompress(),
      // Turns an imported `.po` into runtime messages, split into a core boot chunk plus lazy
      // per-route slices so non-boot pages (Settings, Stats, Health, Discover, Glossary) don't add
      // to cold boot.
      splitCatalogs(),
      splitIcons(),
      stableInlineStyles(),
      // The `t` / `Trans` / `plural` macros are a build-time transform, and `@vitejs/plugin-react` is
      // oxc-based from v6 with no Babel hook of its own, so the transform runs as its own pass. The
      // preset filters on the macro import, so files that never mention Lingui skip Babel entirely.
      babel({ presets: [linguiTransformerBabelPreset()] }),
    ],
    resolve: {
      alias: {
        // The catalogs live at the repo root (see lingui.config.js), one directory above this
        // package. A relative `../../locales/...` specifier resolves fine in dev and on some
        // platforms' production builds, but Rolldown's module resolution for a path that escapes
        // the package root was observed to fail only in the Linux/musl Docker build, not on the
        // Windows machine building the same commit, an alias resolves to an absolute path up
        // front and sidesteps that boundary check entirely.
        '@locales': path.resolve(__dirname, '../locales'),
      },
    },
    build: {
      rolldownOptions: {
        output: {
          // Every catalog is a file called client.po, so by default its chunk is client-<hash>.js and
          // indistinguishable from any other module named client. The Dockerfiles count these chunks
          // to prove the catalogs reached the bundle, so they get a name nothing else can have.
          chunkFileNames: (chunk) => {
            const m = chunk.facadeModuleId?.match(/[\\/]locales[\\/]([^\\/]+)[\\/]client\.po(?:\?slice=([\w-]+))?$/)
            if (m) {
              const [, locale, slice] = m
              return slice ? `assets/locale-${slice}-${locale}-[hash].js` : `assets/catalog-${locale}-[hash].js`
            }
            return 'assets/[name]-[hash].js'
          },
          codeSplitting: {
            minSize: 30_000,
            groups: [
              // Keep boot icons in one tiny initial chunk; lazy-only shared icons stay out of boot.
              { name: 'icons-boot', test: /^\0maki-icon:/, tags: ['$initial'], minSize: 0, priority: 16 },
              { name: 'icons-shared', test: /^\0maki-icon:/, minShareCount: 2, minSize: 0, priority: 15 },
              {
                name: 'vendor-react',
                test: /[\\/]node_modules[\\/](?:react|react-dom|scheduler|react-router|react-router-dom|@tanstack[\\/]react-query|@tanstack[\\/]query-core)[\\/]/,
                priority: 25,
              },
              {
                name: 'vendor-mantine',
                test: /[\\/]node_modules[\\/](?:@mantine[\\/]core|@mantine[\\/]hooks|@floating-ui)[\\/]/,
                priority: 20,
              },
              {
                name: 'vendor-signalr',
                test: /[\\/]node_modules[\\/]@microsoft[\\/]signalr[\\/]/,
                priority: 25,
              },
              // Keep boot-shared app modules in one cached chunk. Tagging with `$initial` guarantees
              // modules reachable only from lazy routes can never leak into the eager boot graph.
              {
                name: 'app-core',
                test: /[\\/]src[\\/]/,
                tags: ['$initial'],
                minShareCount: 2,
                priority: 12,
              },
              // Coalesce lightweight UI/lib primitives shared across shell pages so they compress
              // together without fragmenting route preloads or riding into the reader chunk.
              {
                name: 'pages-shared',
                test: /[\\/]src[\\/](?:components[\\/](?:ui[\\/](?:SelectionBar|Rail|PageBar|TabStage|CoverCard|FigureStrip|ListToolbar|PageHeader|viewPrefs|TagChip|SearchInput|SectionHeader|SkeletonSwap|TableSkeleton|RailSkeleton|ScoreInline|OverflowButton|Panel|PanelTitle|SurfaceFrame|StatusDot|hiddenPicks|seriesNotifications)|ListControls|SectionErrorBoundary|BinNote|PermanentDeleteFallback|PosterSkeletons|SelectCards|MetadataSiteIcon|LuckyButton|catalogueLabels)|lib[\\/](?:selection|rovingFocus|reorder|listFormat|useWindowedRows|lucky|readingMetrics|synopsis|leadTags|fuzzySearch|series)|api[\\/](?:titles|recycleBin|seriesMetadata)|sourceIcons)\.tsx?$/,
                minShareCount: 3,
                minSize: 10_000,
                priority: 8,
              },
            ],
          },
        },
      },
    },
    server: {
      // Honor an externally assigned port (e.g. the preview harness); default 5173.
      port: Number(process.env.PORT) || 5173,
      // The message catalogs live at the repo root so the API can embed the same files; without this
      // the dev server refuses to serve anything above `frontend/`.
      fs: { allow: ['..'] },
      proxy: {
        '/api': { target: api, changeOrigin: false },
        '/initialize.json': { target: api, changeOrigin: false },
        '/signalr': {
          target: api,
          ws: true,
          changeOrigin: false,
        },
      },
    },
  }
})
