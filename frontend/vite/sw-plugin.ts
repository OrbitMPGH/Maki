import { createHash } from 'node:crypto'
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs'
import path from 'node:path'
import { build, type Plugin } from 'vite'

const SHELL_FILES = ['index.html', 'manifest.webmanifest', 'favicon.svg']
const OFFLINE_ROUTE =
  /[\\/]src[\\/](?:pages[\\/](?:(?:HomePage|LibraryPage)|series[\\/]SeriesDetailPage|reader[\\/](?:ReaderPage|ReaderSettings))|components[\\/](?:SeriesFilesSection|notes[\\/](?:NotesPanel|NotesDropdown)|library[\\/](?:LibraryTable|LibraryFilterPanel)))\.tsx$/
const CORE_LATIN_FONT = /^(?:onest-latin-wght|bricolage-grotesque-latin-title)-normal-[^.]+\.woff2$/

function list(dir: string): string[] {
  if (!existsSync(dir)) return []
  return readdirSync(dir).filter((name) => statSync(path.join(dir, name)).isFile())
}

function htmlAssets(html: string): string[] {
  const found: string[] = []
  for (const match of html.matchAll(/(?:src|href)="(\/assets\/[^"]+)"/g)) {
    found.push(match[1])
  }
  return found
}

/**
 * Builds `sw.js` once the app bundle is on disk, so the precache list names the files this build
 * actually emitted. Only the shell and offline-reading routes are precached upfront; other routes,
 * locales, and non-latin font subsets cache on first visit and stay in `assets` until the next build.
 */
export function serviceWorker(): Plugin {
  let root = ''
  let outDir = ''
  const offlineAssets = new Set<string>()
  return {
    name: 'maki:service-worker',
    apply: 'build',
    configResolved(config) {
      root = config.root
      outDir = path.resolve(config.root, config.build.outDir)
    },
    generateBundle(_options, bundle) {
      offlineAssets.clear()
      const chunks = new Map<string, { imports: string[]; css: string[] }>()
      const queue: string[] = []
      for (const item of Object.values(bundle)) {
        if (item.type !== 'chunk') continue
        const meta = (item as { viteMetadata?: { importedCss?: Set<string> } }).viteMetadata
        chunks.set(item.fileName, {
          imports: item.imports,
          css: meta?.importedCss ? [...meta.importedCss] : [],
        })
        if (item.isEntry || (item.facadeModuleId && OFFLINE_ROUTE.test(item.facadeModuleId))) {
          queue.push(item.fileName)
        }
      }
      const visited = new Set<string>()
      while (queue.length > 0) {
        const file = queue.pop()!
        if (visited.has(file)) continue
        visited.add(file)
        offlineAssets.add(`/${file}`)
        const info = chunks.get(file)
        if (!info) continue
        for (const css of info.css) offlineAssets.add(`/${css}`)
        for (const dep of info.imports) {
          if (!visited.has(dep)) queue.push(dep)
        }
      }
    },
    async closeBundle() {
      const assets = list(path.join(outDir, 'assets'))
      const assetSet = new Set(assets.map((name) => `/assets/${name}`))
      const indexPath = path.join(outDir, 'index.html')
      const precacheSet = new Set<string>([
        ...SHELL_FILES.filter((name) => existsSync(path.join(outDir, name))).map((name) => `/${name}`),
        ...list(path.join(outDir, 'icons'))
          .filter((name) => name.endsWith('.png'))
          .map((name) => `/icons/${name}`),
        ...assets.filter((name) => CORE_LATIN_FONT.test(name)).map((name) => `/assets/${name}`),
      ])
      if (existsSync(indexPath)) {
        for (const url of htmlAssets(readFileSync(indexPath, 'utf8'))) {
          if (assetSet.has(url)) precacheSet.add(url)
        }
      }
      for (const url of offlineAssets) {
        if (assetSet.has(url)) precacheSet.add(url)
      }

      const precache = [...precacheSet].sort()
      const allAssets = [...assetSet].sort()

      // Hashed names change with their content; index.html and the public files do not, so their
      // bytes go into the id too.
      const hash = createHash('sha256')
      for (const url of precache) {
        hash.update(url)
        if (!url.startsWith('/assets/')) hash.update(readFileSync(path.join(outDir, url)))
      }
      const buildId = hash.digest('hex').slice(0, 12)

      await build({
        configFile: false,
        root,
        logLevel: 'warn',
        plugins: [],
        publicDir: false,
        define: {
          __PRECACHE__: JSON.stringify(precache),
          __ASSETS__: JSON.stringify(allAssets),
          __BUILD_ID__: JSON.stringify(buildId),
        },
        build: {
          emptyOutDir: false,
          copyPublicDir: false,
          outDir,
          rolldownOptions: {
            input: path.resolve(root, 'src/sw/sw.ts'),
            output: { entryFileNames: 'sw.js', format: 'iife', codeSplitting: false },
          },
        },
      })
    },
  }
}
